namespace Everywhere.StrategyEngine.Conditions;

/// <summary>
/// Matches when the specified chat plugin key is enabled in the evaluation context.
/// </summary>
public sealed class PluginEnabledCondition : IStrategyCondition
{
    /// <summary>
    /// Fully qualified plugin key (for example <c>builtin.web</c> or <c>mod.creator</c>).
    /// </summary>
    public required string PluginKey { get; init; }

    /// <inheritdoc />
    public bool Evaluate(StrategyContext context) =>
        context.EnabledPluginKeys?.Contains(PluginKey) == true;
}
