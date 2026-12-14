using Everywhere.Navigation;

namespace Everywhere.Modding;

/// <summary>
/// Handles <c>sylinko-everywhere://mods/...</c> protocol callbacks by validating requests through
/// <see cref="ModDeepLink"/> and forwarding them to <see cref="INavigationService"/>.
/// </summary>
public sealed class ModUrlProtocolHandler(INavigationService navigationService) : IUrlProtocolHandler
{
    /// <inheritdoc />
    public string Host => ModDeepLink.ModsHost;

    /// <inheritdoc />
    public Task<bool> HandleAsync(Uri uri, CancellationToken cancellationToken = default)
    {
        if (!ModDeepLink.TryParse(uri.AbsoluteUri, out var request))
        {
            return Task.FromResult(false);
        }

        navigationService.Navigate(request.ToNavigationRoute(), ensureMainWindow: true);
        return Task.FromResult(true);
    }
}
