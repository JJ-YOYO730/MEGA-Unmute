namespace MeetingAudioAgent.Core.Net;

/// <summary>Handlers for the long-lived API clients. Connections are recycled periodically so a
/// running app picks up DNS changes of the configured service endpoints.</summary>
public static class ApiHttp
{
    public static readonly TimeSpan ConnectionLifetime = TimeSpan.FromMinutes(10);

    public static SocketsHttpHandler CreateHandler(bool useCookies = true) => new()
    {
        AllowAutoRedirect = false,
        UseCookies = useCookies,
        PooledConnectionLifetime = ConnectionLifetime,
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2)
    };
}
