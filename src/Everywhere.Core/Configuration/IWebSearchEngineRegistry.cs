using Everywhere.Web;

namespace Everywhere.Configuration;

/// <summary>
/// Manages built-in and mod-contributed web search engine providers without persisting dynamic mod entries into host settings.
/// </summary>
public interface IWebSearchEngineRegistry
{
    /// <summary>
    /// Gets the current snapshot of available providers (built-in providers followed by active mod providers).
    /// </summary>
    IReadOnlyList<IWebSearchEngineProvider> Providers { get; }

    /// <summary>
    /// Occurs when the set of registered providers changes.
    /// </summary>
    event EventHandler? ProvidersChanged;

    /// <summary>
    /// Finds an active provider by identifier (case-insensitive).
    /// </summary>
    /// <param name="id">The provider identifier.</param>
    /// <returns>The matching provider, or <see langword="null"/> if not registered.</returns>
    IWebSearchEngineProvider? TryGetProvider(string? id);

    /// <summary>
    /// Creates a connector for the requested provider, tracking active usage for dynamically registered mod providers so retirement waits for in-flight calls to drain.
    /// </summary>
    /// <param name="id">The provider identifier.</param>
    /// <param name="httpClientFactory">Factory used to create the underlying HTTP client.</param>
    /// <returns>A connector instance, or <see langword="null"/> if the provider is not registered or is retiring.</returns>
    IWebSearchEngineConnector? TryCreateConnector(string? id, IHttpClientFactory httpClientFactory);

    /// <summary>
    /// Registers a mod-supplied web search engine provider.
    /// Disposing the returned registration removes the provider immediately and waits for any in-flight search calls to drain.
    /// </summary>
    /// <param name="provider">The provider to register.</param>
    /// <returns>An asynchronous registration handle whose disposal revokes the provider.</returns>
    IAsyncDisposable RegisterProvider(IWebSearchEngineProvider provider);
}
