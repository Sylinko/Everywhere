namespace Everywhere.StrategyEngine;

/// <summary>
/// Standard execution priority tiers for <see cref="IStrategyHook"/> implementations.
/// Higher values execute earlier, matching <see cref="Strategy.Priority"/>.
/// </summary>
public static class StrategyHookPriority
{
    /// <summary>
    /// Priority tier for pre-activation interceptors, validators, and rewriters.
    /// </summary>
    public const int Intercept = 1000;

    /// <summary>
    /// Default priority tier for action-backed strategy handlers.
    /// </summary>
    public const int Default = 0;

    /// <summary>
    /// Priority tier for post-activation observers such as analytics or logging.
    /// </summary>
    public const int Observe = -1000;
}

/// <summary>
/// Receives lifecycle callbacks when strategies are activated in the chat UI.
/// Register implementations through <see cref="IStrategyRegistry.RegisterHook"/> or by
/// implementing this interface on a registered <see cref="IStrategyProvider"/>.
/// </summary>
public interface IStrategyHook
{
    /// <summary>
    /// Gets the execution priority for this hook. Higher values execute earlier.
    /// </summary>
    int Priority => StrategyHookPriority.Default;

    /// <summary>
    /// Gets a value indicating whether this hook should still be invoked after an earlier hook
    /// sets <see cref="IStrategyActivationContext.IsHandled"/> to <see langword="true"/>.
    /// </summary>
    bool ShouldInvokeWhenHandled => false;

    /// <summary>
    /// Invoked when a strategy is activated in the chat UI.
    /// Set <see cref="IStrategyActivationContext.IsHandled"/> to <see langword="true"/>
    /// to stop propagation to normal hooks and suppress the default attach-to-draft behavior.
    /// </summary>
    ValueTask OnActivateAsync(
        Strategy strategy,
        IStrategyActivationContext context,
        CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
}
