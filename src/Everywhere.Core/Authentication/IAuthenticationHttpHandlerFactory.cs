using System.Net;

namespace Everywhere.Authentication;

/// <summary>
/// Creates proxy-aware, security-hardened primary <see cref="HttpMessageHandler"/> instances
/// for authentication flows and mod-owned resource transports.
/// </summary>
public interface IAuthenticationHttpHandlerFactory
{
    /// <summary>
    /// Creates a new <see cref="HttpMessageHandler"/> wired to the host's dynamic proxy settings.
    /// Defaults disable automatic redirects and cookie storage to protect bearer and OAuth tokens.
    /// </summary>
    HttpMessageHandler CreateHandler(bool allowAutoRedirect = false, bool useCookies = false);
}

internal sealed class AuthenticationHttpHandlerFactory(IWebProxy webProxy) : IAuthenticationHttpHandlerFactory
{
    public HttpMessageHandler CreateHandler(bool allowAutoRedirect = false, bool useCookies = false) =>
        new HttpClientHandler
        {
            Proxy = webProxy,
            UseProxy = true,
            AllowAutoRedirect = allowAutoRedirect,
            UseCookies = useCookies
        };
}
