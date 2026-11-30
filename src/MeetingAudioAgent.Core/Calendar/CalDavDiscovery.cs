using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace MeetingAudioAgent.Core.Calendar;

internal static class CalDavDiscovery
{
    private static readonly XNamespace Dav = "DAV:";
    private static readonly XNamespace CalDav = "urn:ietf:params:xml:ns:caldav";
    private static readonly HttpMethod PropFind = new("PROPFIND");
    private const string WellKnown = "/.well-known/caldav";
    private const int MaximumXmlSize = 1_048_576;
    private const string Properties = """
        <D:propfind xmlns:D="DAV:" xmlns:C="urn:ietf:params:xml:ns:caldav"><D:prop>
          <D:current-user-principal/><D:resourcetype/><D:displayname/>
          <C:calendar-home-set/><C:supported-calendar-component-set/><C:schedule-default-calendar-URL/>
        </D:prop></D:propfind>
        """;

    internal static async Task<CalendarAccount> ResolveAsync(HttpClient http, CalendarAccount account, CancellationToken ct)
    {
        var endpoint = new Uri(account.CalendarUrl);
        if (endpoint.AbsolutePath.TrimEnd('/') is not ("" or WellKnown)) return account;

        var origin = new Uri(endpoint.GetLeftPart(UriPartial.Authority));
        var candidates = new[] { endpoint, new Uri(origin, WellKnown), origin }.Distinct();
        foreach (var candidate in candidates)
        {
            var collection = await FindCollectionAsync(http, account, origin, candidate, ct).ConfigureAwait(false);
            if (collection is not null) return account with { CalendarUrl = collection.AbsoluteUri };
        }
        throw new InvalidDataException("未能发现 CalDAV 日历，请检查服务器地址或输入完整日历地址。");
    }

    private static async Task<Uri?> FindCollectionAsync(HttpClient http, CalendarAccount account, Uri origin, Uri entry, CancellationToken ct)
    {
        var root = await ReadPropertiesAsync(http, account, origin, entry, "0", ct).ConfigureAwait(false);
        var self = root.FirstOrDefault();
        if (self?.IsCalendar == true) return self.Address;

        var principal = self?.Principal;
        var principalInfo = principal is null || principal == self?.Address ? self
            : (await ReadPropertiesAsync(http, account, origin, principal, "0", ct).ConfigureAwait(false)).FirstOrDefault();
        var homes = (self?.Homes ?? []).Concat(principalInfo?.Homes ?? []).Distinct().ToArray();
        var calendars = new List<Collection>();
        foreach (var home in homes.Length == 0 ? [self?.Address ?? entry] : homes.Take(4))
        {
            var children = await ReadPropertiesAsync(http, account, origin, home, "1", ct).ConfigureAwait(false);
            calendars.AddRange(children.Where(item => item.IsCalendar));
        }

        var eligible = calendars.DistinctBy(item => item.Address).ToArray();
        var preferred = principalInfo?.DefaultCalendar ?? self?.DefaultCalendar;
        if (preferred is not null && eligible.Any(item => item.Address == preferred)) return preferred;
        if (eligible.Length <= 1) return eligible.FirstOrDefault()?.Address;
        var namedPrimary = eligible.Where(item => IsPrimaryName(item.Name)
            || IsPrimaryName(item.Address.Segments.LastOrDefault()?.Trim('/'))).ToArray();
        if (namedPrimary.Length == 1) return namedPrimary[0].Address;
        throw new InvalidDataException("发现多个可用日历，请填写要同步的完整日历地址。");
    }

    private static bool IsPrimaryName(string? value) => value?.ToLowerInvariant() is "primary" or "calendar" or "personal calendar" or "个人日历" or "我的日历";

    private static async Task<Collection[]> ReadPropertiesAsync(HttpClient http, CalendarAccount account, Uri origin, Uri start,
        string depth, CancellationToken cancellationToken)
    {
        var address = start;
        for (var redirects = 0; redirects < 4; redirects++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            using var request = new HttpRequestMessage(PropFind, address);
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(account.UserName + ":" + account.Password)));
            request.Headers.TryAddWithoutValidation("Depth", depth);
            request.Content = new StringContent(Properties, Encoding.UTF8, "application/xml");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if ((int)response.StatusCode is 301 or 302 or 307 or 308)
            {
                var next = SafeAddress(origin, address, response.Headers.Location?.OriginalString);
                if (next is null || next == address) return [];
                address = next;
                continue;
            }
            if (response.StatusCode == HttpStatusCode.Unauthorized) throw new InvalidDataException("CalDAV 授权失败，请检查账号和授权密码。");
            if (response.StatusCode != HttpStatusCode.MultiStatus) return [];
            await using var body = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var payload = new MemoryStream();
            var chunk = new byte[8192];
            int count;
            while ((count = await body.ReadAsync(chunk.AsMemory(), timeout.Token).ConfigureAwait(false)) != 0)
            {
                if (payload.Length + count > MaximumXmlSize) throw new InvalidDataException("CalDAV 日历发现响应过大。");
                payload.Write(chunk, 0, count);
            }
            payload.Position = 0;
            using var reader = XmlReader.Create(payload, new XmlReaderSettings { Async = true, DtdProcessing = DtdProcessing.Prohibit,
                MaxCharactersInDocument = MaximumXmlSize, XmlResolver = null });
            var document = await XDocument.LoadAsync(reader, LoadOptions.None, timeout.Token).ConfigureAwait(false);
            if (document.Root?.Name != Dav + "multistatus") return [];
            return document.Root.Elements(Dav + "response").Select(item => ReadCollection(origin, address, item))
                .OfType<Collection>().ToArray();
        }
        return [];
    }

    private static Collection? ReadCollection(Uri origin, Uri requestUri, XElement item)
    {
        var address = SafeAddress(origin, requestUri, (string?)item.Element(Dav + "href"));
        if (address is null) return null;
        var props = item.Elements(Dav + "propstat")
            .Where(stat => ((string?)stat.Element(Dav + "status"))?.Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1) == "200")
            .Elements(Dav + "prop").SelectMany(prop => prop.Elements()).ToLookup(prop => prop.Name);
        var isCalendar = props[Dav + "resourcetype"].Elements(CalDav + "calendar").Any();
        var componentSet = props[CalDav + "supported-calendar-component-set"].FirstOrDefault();
        if (componentSet is not null && !componentSet.Elements(CalDav + "comp").Any(component =>
            string.Equals((string?)component.Attribute("name"), "VEVENT", StringComparison.OrdinalIgnoreCase))) isCalendar = false;
        var principal = SafeAddress(origin, requestUri, (string?)props[Dav + "current-user-principal"].Elements(Dav + "href").FirstOrDefault());
        var homes = props[CalDav + "calendar-home-set"].Elements(Dav + "href").Select(node => SafeAddress(origin, requestUri, node.Value))
            .OfType<Uri>().ToArray();
        var preferred = SafeAddress(origin, requestUri, (string?)props[CalDav + "schedule-default-calendar-URL"].Elements(Dav + "href").FirstOrDefault());
        return new(address, (string?)props[Dav + "displayname"].FirstOrDefault(), isCalendar, principal, homes, preferred);
    }

    private static Uri? SafeAddress(Uri origin, Uri relativeTo, string? value) => !string.IsNullOrWhiteSpace(value)
        && Uri.TryCreate(relativeTo, value, out var address) && address.Scheme == Uri.UriSchemeHttps && address.Port == origin.Port
        && string.Equals(address.IdnHost, origin.IdnHost, StringComparison.OrdinalIgnoreCase)
        && address.UserInfo.Length == 0 && address.Query.Length == 0 && address.Fragment.Length == 0 ? address : null;

    private sealed record Collection(Uri Address, string? Name, bool IsCalendar, Uri? Principal, Uri[] Homes, Uri? DefaultCalendar);
}
