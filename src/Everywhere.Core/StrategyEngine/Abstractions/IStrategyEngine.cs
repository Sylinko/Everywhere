namespace Everywhere.StrategyEngine;

/// <summary>
/// The main entry point for the Strategy Engine.
/// Orchestrates strategy matching and activation hook dispatch.
/// </summary>
public interface IStrategyEngine
{
    /// <summary>
    /// The strategy registry containing all available strategies and hooks.
    /// </summary>
    IStrategyRegistry Registry { get; }

    /// <summary>
    /// Evaluates all strategies against the current context and returns matching ones.
    /// Deduplicated and sorted by priority.
    /// </summary>
    /// <param name="context">The strategy context to evaluate.</param>
    /// <returns>List of matching strategies, sorted by priority (descending).</returns>
    IReadOnlyList<Strategy> GetStrategies(StrategyContext context);

    /// <summary>
    /// Dispatches registered <see cref="IStrategyHook"/> implementations in descending priority order.
    /// Normal hooks are skipped once <see cref="IStrategyActivationContext.IsHandled"/> becomes <see langword="true"/>,
    /// while hooks with <see cref="IStrategyHook.ShouldInvokeWhenHandled"/> enabled still execute.
    /// </summary>
    Task ActivateAsync(
        Strategy strategy,
        IStrategyActivationContext context,
        CancellationToken cancellationToken = default);
}
