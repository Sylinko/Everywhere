namespace Everywhere.Modding.DevHost;

/// <summary>
/// Manages lifecycle and discovery of isolated mod dev host sessions.
/// </summary>
public interface IModDevHostService
{
    /// <summary>
    /// Gets all currently tracked isolated dev host sessions.
    /// </summary>
    IReadOnlyCollection<IModDevHostSession> Sessions { get; }

    /// <summary>
    /// Launches an isolated dev host instance, connects its RPC channel, and waits until startup readiness completes.
    /// </summary>
    Task<IModDevHostSession> LaunchAsync(ModDevHostLaunchOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Looks up a tracked session by identifier, returning <see langword="null"/> if not found.
    /// </summary>
    IModDevHostSession? TryGetSession(string sessionId);

    /// <summary>
    /// Stops and cleans up the session identified by <paramref name="sessionId"/>.
    /// </summary>
    Task StopSessionAsync(string sessionId, CancellationToken cancellationToken = default);
}
