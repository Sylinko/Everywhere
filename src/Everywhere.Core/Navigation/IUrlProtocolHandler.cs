namespace Everywhere.Navigation;

/// <summary>
/// Handles custom protocol callbacks routed by <see cref="UrlProtocolRouter"/> for a single URI host.
/// </summary>
public interface IUrlProtocolHandler
{
    /// <summary>
    /// Gets the case-insensitive URI host claimed by this handler (for example <c>"callback"</c> or <c>"mods"</c>).
    /// </summary>
    string Host { get; }

    /// <summary>
    /// Processes an incoming <c>sylinko-everywhere://</c> callback URI targeting <see cref="Host"/>.
    /// </summary>
    Task<bool> HandleAsync(Uri uri, CancellationToken cancellationToken = default);
}
