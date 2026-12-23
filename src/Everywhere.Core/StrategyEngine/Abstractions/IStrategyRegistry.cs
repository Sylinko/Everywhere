namespace Everywhere.StrategyEngine;

/// <summary>
/// Registry responsible for collecting strategies and hooks from built-in and dynamic providers.
/// </summary>
public interface IStrategyRegistry
{
    /// <summary>
    /// Raised after strategies or hooks are registered or unregistered.
    /// Subscribers must not assume the event is raised on the UI thread.
    /// </summary>
    event EventHandler? Changed;

    /// <summary>
    /// Registers a dynamic strategy provider and returns an idempotent handle that removes it on disposal.
    /// If <paramref name="provider"/> also implements <see cref="IStrategyHook"/>, it is automatically
    /// registered as a hook and unregistered atomically when the returned handle is disposed.
    /// </summary>
    IDisposable RegisterProvider(IStrategyProvider provider);

    /// <summary>
    /// Registers a dynamic strategy hook and returns an idempotent handle that removes it on disposal.
    /// </summary>
    IDisposable RegisterHook(IStrategyHook hook);

    /// <summary>
    /// Gets all registered strategy definitions with namespace-qualified identifiers.
    /// </summary>
    IEnumerable<Strategy> GetRegisteredStrategies();

    /// <summary>
    /// Gets all registered hooks, deduplicated by reference identity and ordered by priority descending.
    /// </summary>
    IEnumerable<IStrategyHook> GetRegisteredHooks();
}
