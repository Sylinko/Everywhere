using System.Net;
using Everywhere.Initialization;

namespace Everywhere.Authentication;

/// <summary>
/// Creates proxy-aware, security-hardened primary <see cref="HttpMessageHandler"/> instances
/// for authentication flows and mod-owned resource transports. Connections are established
/// through <see cref="Everywhere.Common.HappyEyeballsConnector"/>.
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
        NetworkExtension.CreatePrimaryHttpHandler(webProxy, useProxy: true, allowAutoRedirect, useCookies);
}
