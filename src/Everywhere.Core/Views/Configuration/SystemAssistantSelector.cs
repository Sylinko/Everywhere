using Everywhere.AI;
using Everywhere.Common;

namespace Everywhere.Views;

/// <summary>
/// Selects and edits a <see cref="AI.SystemAssistant"/> slot with specialization-aware
/// automatic preview resolution and model capability validation.
/// </summary>
public sealed class SystemAssistantSelector(SystemAssistant systemAssistant) : HybridAssistantSelector
{
    /// <summary>
    /// Gets the system assistant slot edited by this selector.
    /// </summary>
    public SystemAssistant SystemAssistant { get; } = systemAssistant;

    /// <inheritdoc />
    protected override Type StyleKeyOverride => typeof(HybridAssistantSelector);

    private AssistantSpecializationResolver? _resolver;

    /// <inheritdoc />
    protected override void OnResolveServices()
    {
        _resolver = ServiceLocator.Resolve<AssistantSpecializationResolver>();
    }

    /// <inheritdoc />
    protected override DirectLocaleKey? ResolveAutoPreviewKey()
    {
        if (Settings?.Model.SelectedCustomAssistant is not { } currentAssistant)
        {
            return null;
        }

        var resolved = _resolver?.TryResolveAuto(currentAssistant, SystemAssistant.RequiredSpecializations)?.Assistant ??
            currentAssistant;
        return ResolveAssistantDisplayKey(resolved);
    }

    /// <inheritdoc />
    protected override DynamicLocaleKey? ResolveValidationErrorKey(HybridAssistant hybridAssistant, CustomAssistant? matchedCustom)
    {
        if (base.ResolveValidationErrorKey(hybridAssistant, matchedCustom) is { } baseError)
        {
            return baseError;
        }

        var specializations = SystemAssistant.RequiredSpecializations;
        if (specializations == ModelSpecializations.Default) return null;

        var effectiveConfig = hybridAssistant switch
        {
            ManualHybridAssistant manual => manual.Assistant.Configuration,
            CustomHybridAssistant => matchedCustom?.Configuration,
            _ => (_resolver?.TryResolveAuto(Settings?.Model.SelectedCustomAssistant, specializations)?.Assistant ??
                Settings?.Model.SelectedCustomAssistant)?.Configuration
        };

        if (effectiveConfig is null || string.IsNullOrWhiteSpace(effectiveConfig.ModelId)) return null;

        if (specializations.HasFlag(ModelSpecializations.ToolApproval) && !effectiveConfig.SupportsToolCall)
        {
            return new DynamicLocaleKey(LocaleKey.HybridAssistant_ValidationError_ToolCallNotSupported);
        }

        if (specializations.HasFlag(ModelSpecializations.ImageUnderstanding) && !effectiveConfig.InputModalities.HasFlag(Modalities.Image))
        {
            return new DynamicLocaleKey(LocaleKey.HybridAssistant_ValidationError_ImageInputNotSupported);
        }

        return null;
    }
}
