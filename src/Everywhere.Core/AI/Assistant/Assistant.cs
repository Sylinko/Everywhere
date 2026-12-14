using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using Avalonia.Data;
using Avalonia.Data.Converters;
using CommunityToolkit.Mvvm.ComponentModel;
using Everywhere.Configuration;
using Everywhere.Views;

namespace Everywhere.AI;

[GeneratedSettingsItems]
public partial class Assistant : ObservableValidator
{
    [AllowNull]
    [SettingsItemIgnore]
    public AssistantConfiguration Configuration
    {
        get => _configuration;
        set
        {
            // Settings may explicitly contain JSON null.
            value ??= new OfficialAssistantConfiguration();
            if (ReferenceEquals(_configuration, value)) return;

            _configuration.PropertyChanged -= HandleConfigurationPropertyChanged;
            _configuration = value;
            value.PropertyChanged += HandleConfigurationPropertyChanged;
            OnPropertyChanged();
            OnPropertyChanged(nameof(EffectiveSchemaOptions));
            OnPropertyChanged(nameof(EffectiveReasoningOptions));
            OnPropertyChanged(nameof(EffectiveReasoningToggleOptions));
            OnConfigurationPropertyChanged(null);
        }
    }

    [JsonIgnore]
    [DynamicLocaleKey(LocaleKey.Assistant_ConfiguratorSelector_Header)]
    [SettingsItem(Classes = ["Ghost"], Index = 0)]
    protected SettingsControl<AssistantConfiguratorSelector> ConfiguratorSelector => new(
        new AssistantConfiguratorSelector
        {
            Assistant = this
        });

    [ObservableProperty]
    [DynamicLocaleKey(
        LocaleKey.Assistant_RequestTimeoutSeconds_Header,
        LocaleKey.Assistant_RequestTimeoutSeconds_Description)]
    [SettingsIntegerItem(IsSliderVisible = false, Group = LocaleKey.Assistant_AdvancedSettings, Index = 0)]
    [DefaultValue(20)]
    public partial int RequestTimeoutSeconds { get; set; } = 20;

    /// <summary>
    /// Maximum retries for eligible request failures; -1 allows unlimited retries.
    /// </summary>
    [ObservableProperty]
    [DynamicLocaleKey(LocaleKey.Assistant_RequestMaxRetries_Header, LocaleKey.Assistant_RequestMaxRetries_Description)]
    [SettingsIntegerItem(Min = -1, IsSliderVisible = false, Group = LocaleKey.Assistant_AdvancedSettings, Index = 1)]
    [DefaultValue(5)]
    public partial int RequestMaxRetries { get; set; } = 5;

    [AllowNull]
    [DynamicLocaleKey(LocaleKey.Assistant_RequestHeaders_Header)]
    [SettingsTemplatedItem(
        Classes = ["FullWidth"],
        Group = LocaleKey.Assistant_AdvancedSettings,
        Index = 2,
        Modifier = nameof(BindRequestHeadersVisibility))]
    public ObservableHttpHeaderCollection RequestHeaders
    {
        get;
        // Settings may explicitly contain JSON null.
        set => SetProperty(ref field, value ?? []);
    } = [];

    [DynamicLocaleKey(LocaleKey.Assistant_OpenAIOptions_Header)]
    [SettingsItem(Group = LocaleKey.Assistant_AdvancedSettings, Index = int.MaxValue, Modifier = nameof(BindSchemaOptionsVisibility))]
    [SettingsItems(IsExpanded = false)]
    public OpenAIOptions OpenAIOptions { get; } = new();

    [DynamicLocaleKey(LocaleKey.Assistant_OpenAIResponsesOptions_Header)]
    [SettingsItem(Group = LocaleKey.Assistant_AdvancedSettings, Index = int.MaxValue, Modifier = nameof(BindSchemaOptionsVisibility))]
    [SettingsItems(IsExpanded = false)]
    public OpenAIResponsesOptions OpenAIResponsesOptions { get; } = new();

    [DynamicLocaleKey(LocaleKey.Assistant_AnthropicOptions_Header)]
    [SettingsItem(Group = LocaleKey.Assistant_AdvancedSettings, Index = int.MaxValue, Modifier = nameof(BindSchemaOptionsVisibility))]
    [SettingsItems(IsExpanded = false)]
    public AnthropicOptions AnthropicOptions { get; } = new();

    [DynamicLocaleKey(LocaleKey.Assistant_GoogleOptions_Header)]
    [SettingsItem(Group = LocaleKey.Assistant_AdvancedSettings, Index = int.MaxValue, Modifier = nameof(BindSchemaOptionsVisibility))]
    [SettingsItems(IsExpanded = false)]
    public GoogleOptions GoogleOptions { get; } = new();

    [DynamicLocaleKey(LocaleKey.Assistant_GoogleInteractionsOptions_Header)]
    [SettingsItem(Group = LocaleKey.Assistant_AdvancedSettings, Index = int.MaxValue, Modifier = nameof(BindSchemaOptionsVisibility))]
    [SettingsItems(IsExpanded = false)]
    public GoogleInteractionsOptions GoogleInteractionsOptions { get; } = new();

    [DynamicLocaleKey(LocaleKey.Assistant_MistralOptions_Header)]
    [SettingsItem(Group = LocaleKey.Assistant_AdvancedSettings, Index = int.MaxValue, Modifier = nameof(BindSchemaOptionsVisibility))]
    [SettingsItems(IsExpanded = false)]
    public MistralOptions MistralOptions { get; } = new();

    protected SettingsTemplatedItem BindRequestHeadersVisibility(SettingsTemplatedItem item)
    {
        item[!SettingsItem.IsVisibleProperty] = CompiledBinding.Create(
            (Assistant x) => x.Configuration.SupportsCustomRequestHeaders,
            source: this);
        return item;
    }

    protected SettingsTemplatedItem BindSchemaOptionsVisibility(SettingsTemplatedItem item)
    {
        item[!SettingsItem.IsVisibleProperty] = CompiledBinding.Create(
            (Assistant x) => x.Configuration.Schema,
            source: this,
            converter: ObjectConverters.Equal,
            converterParameter: item.Value.As<ModelSchemaOptions>()?.Schema);

        if (item.Value is ReasoningModelSchemaOptions reasoningOptions)
        {
            reasoningOptions.BindReasoningEffortPlaceholder(this);
        }

        if (item.Value is OpenAIResponsesOptions openAIResponsesOptions)
        {
            openAIResponsesOptions.BindSamplingVisibility(this);
        }

        return item;
    }

    [JsonIgnore]
    [SettingsItemIgnore]
    public ModelSchemaOptions? EffectiveSchemaOptions => Configuration.Schema switch
    {
        ModelProviderSchema.OpenAI => OpenAIOptions,
        ModelProviderSchema.OpenAIResponses => OpenAIResponsesOptions,
        ModelProviderSchema.Anthropic => AnthropicOptions,
        ModelProviderSchema.Google => GoogleOptions,
        ModelProviderSchema.GoogleInteractions => GoogleInteractionsOptions,
        ModelProviderSchema.Mistral => MistralOptions,
        _ => null
    };

    [JsonIgnore]
    [SettingsItemIgnore]
    public ReasoningModelSchemaOptions? EffectiveReasoningOptions =>
        EffectiveSchemaOptions as ReasoningModelSchemaOptions;

    [JsonIgnore]
    [SettingsItemIgnore]
    public ToggleableReasoningModelSchemaOptions? EffectiveReasoningToggleOptions =>
        EffectiveSchemaOptions as ToggleableReasoningModelSchemaOptions;

    private AssistantConfiguration _configuration = new OfficialAssistantConfiguration();

    public Assistant()
    {
        _configuration.PropertyChanged += HandleConfigurationPropertyChanged;
    }

    protected virtual void OnConfigurationPropertyChanged(string? propertyName) { }

    private void HandleConfigurationPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AssistantConfiguration.Schema))
        {
            OnPropertyChanged(nameof(EffectiveSchemaOptions));
            OnPropertyChanged(nameof(EffectiveReasoningOptions));
            OnPropertyChanged(nameof(EffectiveReasoningToggleOptions));
        }

        OnConfigurationPropertyChanged(e.PropertyName);
    }
}
