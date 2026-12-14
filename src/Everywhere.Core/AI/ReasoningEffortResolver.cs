namespace Everywhere.AI;

/// <summary>
/// Represents the resolved reasoning behavior to apply for a model request.
/// </summary>
public enum ReasoningMode
{
    /// <summary>
    /// No explicit reasoning toggle or effort override is active; rely on the provider's default behavior.
    /// </summary>
    Default = 0,

    /// <summary>
    /// Reasoning is explicitly disabled.
    /// </summary>
    Disabled = 1,

    /// <summary>
    /// Reasoning is explicitly enabled, optionally with an <see cref="ReasoningResolution.EffectiveEffort"/> level.
    /// </summary>
    Enabled = 2
}

/// <summary>
/// Represents the result of resolving reasoning toggle state and effort values.
/// </summary>
public readonly record struct ReasoningResolution(
    bool CanToggle,
    IReadOnlyList<string> EffortValues,
    ReasoningMode Mode,
    string? EffectiveEffort
);

/// <summary>
/// Resolves reasoning mode and effort levels from user overrides, toggle state, and model catalog capabilities.
/// </summary>
public static class ReasoningEffortResolver
{
    /// <summary>
    /// Resolves reasoning mode and effective effort from user overrides, toggle state, and catalog capabilities.
    /// </summary>
    public static ReasoningResolution Resolve(
        string? userValues,
        string? selectedValue,
        ReasoningToggleState toggleState,
        ReasoningCapabilities capabilities,
        bool supportsProtocolToggle = true)
    {
        var parsedUserValues = userValues?.Split(['|', '｜'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var effortValues = parsedUserValues is { Length: > 0 }
            ? (IReadOnlyList<string>)parsedUserValues
            : capabilities.EffortValues;
        var canToggle = supportsProtocolToggle &&
            capabilities.SupportsToggle &&
            !effortValues.Contains("none", StringComparer.OrdinalIgnoreCase);

        if (!supportsProtocolToggle)
        {
            if (effortValues.Count == 0)
            {
                return new ReasoningResolution(false, effortValues, ReasoningMode.Default, null);
            }

            return new ReasoningResolution(
                false,
                effortValues,
                ReasoningMode.Enabled,
                SelectEffortValue(effortValues, selectedValue));
        }

        if (canToggle)
        {
            return toggleState switch
            {
                ReasoningToggleState.Off => new ReasoningResolution(true, effortValues, ReasoningMode.Disabled, null),
                ReasoningToggleState.On => new ReasoningResolution(
                    true,
                    effortValues,
                    ReasoningMode.Enabled,
                    SelectEffortValue(effortValues, selectedValue)),
                _ => new ReasoningResolution(true, effortValues, ReasoningMode.Default, null)
            };
        }

        if (effortValues.Count == 0)
        {
            var mode = toggleState switch
            {
                ReasoningToggleState.Off => ReasoningMode.Disabled,
                ReasoningToggleState.On => ReasoningMode.Enabled,
                _ => ReasoningMode.Default
            };
            return new ReasoningResolution(false, effortValues, mode, null);
        }

        if (toggleState == ReasoningToggleState.Off)
        {
            return new ReasoningResolution(false, effortValues, ReasoningMode.Disabled, null);
        }

        return new ReasoningResolution(
            false,
            effortValues,
            ReasoningMode.Enabled,
            SelectEffortValue(effortValues, selectedValue));
    }

    private static string? SelectEffortValue(IReadOnlyList<string> effortValues, string? selectedValue)
    {
        if (effortValues.Count == 0) return null;
        return selectedValue is not null && effortValues.Contains(selectedValue, StringComparer.Ordinal)
            ? selectedValue
            : effortValues[effortValues.Count / 2];
    }
}