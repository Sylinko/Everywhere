using Microsoft.Extensions.Logging;

namespace Everywhere.StrategyEngine;

/// <summary>
/// Default implementation of <see cref="IStrategyEngine"/>.
/// Orchestrates strategy collection, matching, and hook dispatch.
/// </summary>
public sealed class StrategyEngine(IStrategyRegistry registry, ILogger<StrategyEngine> logger) : IStrategyEngine
{
    /// <inheritdoc />
    public IStrategyRegistry Registry { get; } = registry;

    /// <inheritdoc />
    public IReadOnlyList<Strategy> GetStrategies(StrategyContext context)
    {
        var results = new List<Strategy>();
        foreach (var strategy in Registry.GetRegisteredStrategies())
        {
            try
            {
                if (strategy.Condition?.Evaluate(context) is not false) results.Add(strategy);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Error evaluating condition for strategy {StrategyId}", strategy.Id);
            }
        }

        return results.AsValueEnumerable().OrderByDescending(s => s.Priority).DistinctBy(s => s.Id).ToArray();
    }

    /// <inheritdoc />
    public async Task ActivateAsync(
        Strategy strategy,
        IStrategyActivationContext context,
        CancellationToken cancellationToken = default)
    {
        foreach (var hook in Registry.GetRegisteredHooks())
        {
            if (context.IsHandled && !hook.ShouldInvokeWhenHandled)
            {
                continue;
            }

            try
            {
                await hook.OnActivateAsync(strategy, context, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Error invoking strategy hook {HookType} for strategy {StrategyId}",
                    hook.GetType().Name,
                    strategy.Id);
            }
        }
    }
}
