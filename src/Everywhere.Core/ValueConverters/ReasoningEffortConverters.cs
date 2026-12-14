using System.Globalization;
using Avalonia.Data.Converters;
using Everywhere.AI;

namespace Everywhere.ValueConverters;

/// <summary>
/// Provides value converters for reasoning toggle and effort resolution in the Everywhere application.
/// </summary>
public static class ReasoningEffortConverters
{
    /// <summary>
    /// Gets a multi-value converter that resolves the display badge text from user input,
    /// selected effort, toggle state, and model reasoning capabilities.
    /// </summary>
    public static IMultiValueConverter EffectiveValue { get; } = new EffectiveValueConverter();

    private sealed class EffectiveValueConverter : IMultiValueConverter
    {
        public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
        {
            if (values.Count != 4 || values.AsValueEnumerable().Any(static value => value == AvaloniaProperty.UnsetValue))
            {
                return AvaloniaProperty.UnsetValue;
            }

            var toggleState = values[2] is ReasoningToggleState state ? state : ReasoningToggleState.Default;
            var capabilities = values[3] is ReasoningCapabilities caps ? caps : ReasoningCapabilities.None;

            var resolution = ReasoningEffortResolver.Resolve(
                values[0] as string,
                values[1] as string,
                toggleState,
                capabilities);

            return resolution.Mode switch
            {
                ReasoningMode.Disabled => LocaleKey.ReasoningToggleState_Off.I18N(),
                ReasoningMode.Enabled when resolution.EffectiveEffort is { Length: > 0 } effort => effort,
                ReasoningMode.Enabled => LocaleKey.ReasoningToggleState_On.I18N(),
                _ => null
            };
        }
    }
}