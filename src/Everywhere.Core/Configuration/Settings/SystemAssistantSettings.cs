using System.Text.Json.Serialization;
using Avalonia.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using Everywhere.AI;
using Everywhere.Views;
using Tabler.Avalonia;

namespace Everywhere.Configuration;

[GeneratedSettingsItems]
public sealed partial class SystemAssistantSettings(IServiceProvider serviceProvider) : SettingsBase(serviceProvider), ISettingsCategory
{
    [SettingsItemIgnore]
    public int Index => 4;

    [SettingsItemIgnore]
    public TablerIconKind Icon => TablerIconKind.Sparkles;

    [SettingsItemIgnore]
    public IDynamicLocaleKey TitleKey { get; } = new DynamicLocaleKey(LocaleKey.SettingsCategory_Settings_SystemAssistant_Header);

    [SettingsItemIgnore]
    public IDynamicLocaleKey? DescriptionKey { get; } = new DynamicLocaleKey(LocaleKey.SettingsCategory_Settings_SystemAssistant_Description);

    /// <summary>
    /// Gets or sets the assistant selection strategy for automatic chat title generation.
    /// </summary>
    [SettingsItemIgnore]
    public HybridAssistant TitleGeneration
    {
        get => TitleGenerationAssistant.HybridAssistant;
        set => SetHybridAssistant(TitleGenerationAssistant, value);
    }

    [JsonIgnore]
    [SettingsItemIgnore]
    public SystemAssistant TitleGenerationAssistant { get; } = new(ModelSpecializations.TitleGeneration);

    [JsonIgnore]
    [DynamicLocaleKey(
        LocaleKey.SystemAssistantSettings_TitleGeneration_Header,
        LocaleKey.SystemAssistantSettings_TitleGeneration_Desription)]
    [SettingsItem]
    public SettingsControl<SystemAssistantSelector> TitleGenerationControl =>
        field ??= CreateSelectorControl(
            TitleGenerationAssistant,
            CompiledBinding.Create((SystemAssistantSettings x) => x.TitleGeneration, source: this, mode: BindingMode.TwoWay),
            TablerIconKind.Wand,
            new DynamicLocaleKey(LocaleKey.HybridAssistant_SelectionMode_Auto));

    /// <summary>
    /// Gets or sets the assistant selection strategy for tool approval reviews.
    /// </summary>
    [SettingsItemIgnore]
    public HybridAssistant ToolApproval
    {
        get => ToolApprovalAssistant.HybridAssistant;
        set => SetHybridAssistant(ToolApprovalAssistant, value);
    }

    [JsonIgnore]
    [SettingsItemIgnore]
    public SystemAssistant ToolApprovalAssistant { get; } = new(ModelSpecializations.ToolApproval);

    [JsonIgnore]
    [DynamicLocaleKey(
        LocaleKey.SystemAssistantSettings_ToolApproval_Header,
        LocaleKey.SystemAssistantSettings_ToolApproval_Description)]
    [SettingsItem(Group = "_ToolApproval")]
    public SettingsControl<SystemAssistantSelector> ToolApprovalControl =>
        field ??= CreateSelectorControl(
            ToolApprovalAssistant,
            CompiledBinding.Create((SystemAssistantSettings x) => x.ToolApproval, source: this, mode: BindingMode.TwoWay),
            TablerIconKind.Link,
            new DynamicLocaleKey(LocaleKey.HybridAssistant_SelectionMode_CurrentAssistant));

    /// <summary>
    /// Gets or sets whether newly started approval reviews can read file contents.
    /// </summary>
    [ObservableProperty]
    [DynamicLocaleKey(
        LocaleKey.SystemAssistantSettings_AllowApprovalFileReads_Header,
        LocaleKey.SystemAssistantSettings_AllowApprovalFileReads_Description)]
    [SettingsItem(Group = "_ToolApproval", IsExperimental = true)]
    public partial bool AllowApprovalFileReads { get; set; }

    /// <summary>
    /// Gets or sets the assistant selection strategy for delegated subagents.
    /// </summary>
    [SettingsItemIgnore]
    public HybridAssistant Subagent
    {
        get => SubagentAssistant.HybridAssistant;
        set => SetHybridAssistant(SubagentAssistant, value);
    }

    [JsonIgnore]
    [SettingsItemIgnore]
    public SystemAssistant SubagentAssistant { get; } = new(ModelSpecializations.Default);

    [JsonIgnore]
    [DynamicLocaleKey(
        LocaleKey.SystemAssistantSettings_Subagent_Header,
        LocaleKey.SystemAssistantSettings_Subagent_Description)]
    [SettingsItem]
    public SettingsControl<SystemAssistantSelector> SubagentControl =>
        field ??= CreateSelectorControl(
            SubagentAssistant,
            CompiledBinding.Create((SystemAssistantSettings x) => x.Subagent, source: this, mode: BindingMode.TwoWay),
            TablerIconKind.Link,
            new DynamicLocaleKey(LocaleKey.HybridAssistant_SelectionMode_CurrentAssistant));

    /// <summary>
    /// Gets or sets the assistant selection strategy for delegated image understanding.
    /// </summary>
    [SettingsItemIgnore]
    public HybridAssistant ImageUnderstanding
    {
        get => ImageUnderstandingAssistant.HybridAssistant;
        set => SetHybridAssistant(ImageUnderstandingAssistant, value);
    }

    [JsonIgnore]
    [SettingsItemIgnore]
    public SystemAssistant ImageUnderstandingAssistant { get; } = new(ModelSpecializations.ImageUnderstanding);

    [JsonIgnore]
    [DynamicLocaleKey(
        LocaleKey.SystemAssistantSettings_ImageUnderstanding_Header,
        LocaleKey.SystemAssistantSettings_ImageUnderstanding_Description)]
    [SettingsItem]
    public SettingsControl<SystemAssistantSelector> ImageUnderstandingControl =>
        field ??= CreateSelectorControl(
            ImageUnderstandingAssistant,
            CompiledBinding.Create((SystemAssistantSettings x) => x.ImageUnderstanding, source: this, mode: BindingMode.TwoWay),
            TablerIconKind.Wand,
            new DynamicLocaleKey(LocaleKey.HybridAssistant_SelectionMode_Auto));

    private void SetHybridAssistant(SystemAssistant target, HybridAssistant? newValue, [CallerMemberName] string? propertyName = null)
    {
        newValue ??= new AutoHybridAssistant();
        if (ReferenceEquals(target.HybridAssistant, newValue)) return;

        target.HybridAssistant = newValue;
        OnPropertyChanged(propertyName);
    }

    private static SettingsControl<SystemAssistantSelector> CreateSelectorControl(
        SystemAssistant systemAssistant,
        BindingBase hybridAssistantBinding,
        TablerIconKind autoModeIcon,
        IDynamicLocaleKey autoModeLabelKey) =>
        new(() => new SystemAssistantSelector(systemAssistant)
        {
            AutoModeIcon = autoModeIcon,
            AutoModeLabelKey = autoModeLabelKey,
            [!HybridAssistantSelector.HybridAssistantProperty] = hybridAssistantBinding,
        });
}
