using System.ComponentModel;
using System.Text.Json.Serialization;
using Avalonia.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using Everywhere.Configuration;
using Everywhere.ValueConverters;
using Riok.Mapperly.Abstractions;

namespace Everywhere.AI;

/// <summary>
/// Specifies the user's three-state preference for reasoning toggle on models or endpoints that support it.
/// </summary>
[TypeConverter(typeof(FallbackEnumConverter))]
public enum ReasoningToggleState
{
    [DynamicLocaleKey(LocaleKey.ReasoningToggleState_Default)]
    Default = 0,

    [DynamicLocaleKey(LocaleKey.ReasoningToggleState_Off)]
    Off = 1,

    [DynamicLocaleKey(LocaleKey.ReasoningToggleState_On)]
    On = 2
}

/// <summary>
/// Base class for protocol options that expose a provider-specific reasoning toggle and effort value.
/// It owns the user-defined choices and selections. Catalog capabilities belong to the model
/// configuration and are supplied when an effective value is resolved.
/// </summary>
public abstract partial class ReasoningModelSchemaOptions : ModelSchemaOptions
{
    /// <summary>
    /// Gets or sets the protocol value entered by the user. A pipe separates multiple ordered choices.
    /// </summary>
    public abstract string? ReasoningEffort { get; set; }

    /// <summary>
    /// Gets or sets the user's selection within the resolved choices.
    /// An unavailable selection is retained and falls back only when resolving the effective value.
    /// </summary>
    [ObservableProperty]
    [SettingsItemIgnore]
    public partial string? SelectedReasoningEffort { get; set; }

    [JsonIgnore]
    [SettingsItemIgnore]
    [MapperIgnore]
    public abstract SettingsItems SettingsItems { get; }

    private SettingsStringItem? _reasoningEffortSettingsItem;

    /// <summary>
    /// Resolves the effective reasoning mode and effort value based on user overrides, toggle state, and model capabilities.
    /// </summary>
    public virtual ReasoningResolution ResolveReasoning(AssistantConfiguration configuration) =>
        ReasoningEffortResolver.Resolve(
            ReasoningEffort,
            SelectedReasoningEffort,
            ReasoningToggleState.Default,
            configuration.DefaultReasoningCapabilities,
            supportsProtocolToggle: false);

    /// <summary>
    /// Resolves the effective reasoning effort value based on the user's input and the default values.
    /// </summary>
    public string? ResolveReasoningEffort(AssistantConfiguration configuration) =>
        ResolveReasoning(configuration).EffectiveEffort;

    /// <summary>
    /// Records the generated input so its catalog placeholder can be bound by the owning assistant.
    /// </summary>
    protected SettingsStringItem RegisterReasoningEffortSettingsItem(SettingsStringItem item)
    {
        _reasoningEffortSettingsItem = item;
        return item;
    }

    internal void BindReasoningEffortPlaceholder(Assistant assistant)
    {
        if (SettingsItems.Count == 0 || _reasoningEffortSettingsItem is not { } item) return;

        item[!SettingsStringItem.PlaceholderTextProperty] = CompiledBinding.Create(
            (Assistant source) => source.Configuration.DefaultReasoningEffortValues,
            source: assistant,
            converter: CommonConverters.JoinStrings,
            converterParameter: "|");
    }
}

/// <summary>
/// Base class for reasoning protocol options that support a native binary reasoning toggle
/// (such as OpenAI-compatible thinking toggles and Anthropic <c>thinking.type</c>).
/// </summary>
public abstract partial class ToggleableReasoningModelSchemaOptions : ReasoningModelSchemaOptions
{
    /// <summary>
    /// Gets or sets the user's three-state reasoning toggle preference.
    /// </summary>
    [ObservableProperty]
    [DynamicLocaleKey(
        LocaleKey.ReasoningModelSchemaOptions_ReasoningToggle_Header,
        LocaleKey.ReasoningModelSchemaOptions_ReasoningToggle_Description)]
    [SettingsItem(Group = "_", Classes = ["Segmented"], Index = -1)]
    public partial ReasoningToggleState ReasoningToggle { get; set; } = ReasoningToggleState.Default;

    /// <inheritdoc />
    public override ReasoningResolution ResolveReasoning(AssistantConfiguration configuration) =>
        ReasoningEffortResolver.Resolve(
            ReasoningEffort,
            SelectedReasoningEffort,
            ReasoningToggle,
            configuration.DefaultReasoningCapabilities,
            supportsProtocolToggle: true);
}