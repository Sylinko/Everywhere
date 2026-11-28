namespace Everywhere.Modding.TestHost;

/// <summary>
/// Manages lifecycle and discovery of isolated mod test host sessions.
/// </summary>
public interface IModTestHostService
{
    /// <summary>
    /// Gets all currently tracked isolated test host sessions.
    /// </summary>
    IReadOnlyCollection<IModTestHostSession> Sessions { get; }

    /// <summary>
    /// Launches an isolated test host instance, connects its RPC channel, and waits until startup readiness completes.
    /// </summary>
    Task<IModTestHostSession> LaunchAsync(ModTestHostLaunchOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Looks up a tracked session by identifier, returning <see langword="null"/> if not found.
    /// </summary>
    IModTestHostSession? TryGetSession(string sessionId);

    /// <summary>
    /// Stops and cleans up the session identified by <paramref name="sessionId"/>.
    /// </summary>
    Task StopSessionAsync(string sessionId, CancellationToken cancellationToken = default);
}
