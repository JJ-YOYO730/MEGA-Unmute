using System.Net;
using MeetingAudioAgent.Core.Calendar;

namespace MeetingAudioAgent.Tests;

public sealed class CalDavDiscoveryTests
{
    private static readonly CalendarAccount Root = new(CalendarProvider.Feishu, "https://calendar.example/", "user", "secret");

    [Fact]
    public async Task FindsPersonalCalendarViaPrincipalAndHome()
    {
        var handler = new Handler(request => request.RequestUri!.AbsolutePath switch
        {
            "/" => Response(Item("/", "<d:current-user-principal><d:href>/users/me/</d:href></d:current-user-principal>")),
            "/users/me/" => Response(Item("/users/me/", "<c:calendar-home-set><d:href>/home/</d:href></c:calendar-home-set>")),
            "/home/" => Response(Item("/home/team/", "<d:resourcetype><c:calendar/></d:resourcetype><d:displayname>Team</d:displayname>")
                + Item("/home/primary/", "<d:resourcetype><c:calendar/></d:resourcetype><d:displayname>个人日历</d:displayname>")),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });
        using var client = new HttpClient(handler);
        var account = await CalDavDiscovery.ResolveAsync(client, Root, CancellationToken.None);
        Assert.Equal("https://calendar.example/home/primary/", account.CalendarUrl);
        Assert.Equal(["/", "/users/me/", "/home/"], handler.Requests.Select(url => url.AbsolutePath));
    }

    [Fact]
    public async Task DiscardsRedirectsAndAddressesFromOtherOrigins()
    {
        var handler = new Handler(request => request.RequestUri!.AbsolutePath == "/"
            ? Response(Item("/", "<d:current-user-principal><d:href>https://other.example/me/</d:href></d:current-user-principal>"))
            : new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://other.example/well-known") } });
        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<InvalidDataException>(() => CalDavDiscovery.ResolveAsync(client, Root, CancellationToken.None));
        Assert.All(handler.Requests, uri => Assert.Equal("calendar.example", uri.Host));
    }

    private static HttpResponseMessage Response(string content) => new(HttpStatusCode.MultiStatus)
    {
        Content = new StringContent($"<d:multistatus xmlns:d='DAV:' xmlns:c='urn:ietf:params:xml:ns:caldav'>{content}</d:multistatus>")
    };

    private static string Item(string href, string properties) => $"""
        <d:response><d:href>{href}</d:href><d:propstat><d:prop>{properties}</d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
        """;

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("PROPFIND", request.Method.Method);
            Assert.Equal("Basic", request.Headers.Authorization?.Scheme);
            Requests.Add(request.RequestUri!);
            return Task.FromResult(respond(request));
        }
    }
}
