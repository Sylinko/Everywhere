using Everywhere.ProcessIsolation.Activation;
using Serilog;

namespace Everywhere.Navigation;

/// <summary>
/// Routes incoming <c>sylinko-everywhere://</c> protocol activations to matching <see cref="IUrlProtocolHandler"/> instances.
/// </summary>
public sealed class UrlProtocolRouter
{
    private readonly Dictionary<string, IUrlProtocolHandler> _handlers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Initializes a new <see cref="UrlProtocolRouter"/> from registered protocol handlers.
    /// </summary>
    public UrlProtocolRouter(IEnumerable<IUrlProtocolHandler> handlers)
    {
        foreach (var handler in handlers)
        {
            if (string.IsNullOrWhiteSpace(handler.Host))
            {
                continue;
            }

            _handlers[handler.Host] = handler;
        }
    }

    /// <summary>
    /// Validates <paramref name="rawUrl"/> and dispatches it to the handler matching its URI host.
    /// </summary>
    public async Task<bool> DispatchAsync(string? rawUrl, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rawUrl) || rawUrl.Length > UrlCallbackActivationRequest.MaximumUrlLength)
        {
            return false;
        }

        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, UrlCallbackActivationRequest.UrlScheme, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!_handlers.TryGetValue(uri.Host, out var handler))
        {
            Log.ForContext<UrlProtocolRouter>().Debug("No protocol handler registered for host '{Host}'.", uri.Host);
            return false;
        }

        return await handler.HandleAsync(uri, cancellationToken).ConfigureAwait(false);
    }
}
