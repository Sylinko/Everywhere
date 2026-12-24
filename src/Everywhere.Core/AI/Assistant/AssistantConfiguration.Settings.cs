using System.Text.Json.Serialization;
using Avalonia.Data;
using Everywhere.Authentication;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Views;
using Riok.Mapperly.Abstractions;

namespace Everywhere.AI;

public sealed partial class OfficialAssistantConfiguration
{
    [JsonIgnore]
    [MapperIgnore]
    [DynamicLocaleKey(LocaleKey.Empty)]
    public SettingsControl<OfficialModelDefinitionSelector> ModelDefinitionSelector =>
        new(() => new OfficialModelDefinitionSelector(ServiceLocator.Resolve<IServiceProvider>(), this));
}

public sealed partial class PresetAssistantConfiguration
{
    [JsonIgnore]
    [SettingsItemIgnore]
    [MapperIgnore]
    public ModelProviderTemplate? ModelProviderTemplate =>
        CatalogProviderTemplate is { } cached && string.Equals(cached.Id, ProviderId, StringComparison.Ordinal)
            ? cached
            : PresetModelTemplates.Providers.FirstOrDefault(template => template.Id == ProviderId);

    [JsonIgnore]
    [SettingsItemIgnore]
    [MapperIgnore]
    public string? ProviderWebsiteUrl =>
        ModelProviderTemplate?.OfficialWebsiteUrl ?? ModelProviderTemplate?.DocumentationUrl;

    [JsonIgnore]
    [SettingsItemIgnore]
    [MapperIgnore]
    public string? ProviderApiKeyUrl =>
        ModelProviderTemplate?.ApiKeyUrl ?? ModelProviderTemplate?.OfficialWebsiteUrl ?? ModelProviderTemplate?.DocumentationUrl;

    [JsonIgnore]
    [SettingsItemIgnore]
    [MapperIgnore]
    public string? ProviderDocumentationUrl =>
        ModelProviderTemplate?.DocumentationUrl is { Length: > 0 } doc &&
        !StringComparer.OrdinalIgnoreCase.Equals(doc, ProviderWebsiteUrl)
            ? doc
            : null;

    [JsonIgnore]
    [MapperIgnore]
    [DynamicLocaleKey(
        LocaleKey.CustomAssistant_ModelProviderTemplate_Header,
        LocaleKey.CustomAssistant_ModelProviderTemplate_Description)]
    [SettingsItem(
        Group = "_",
        DocumentUrlBindingPath = nameof(ProviderWebsiteUrl),
        DocumentTextKey = LocaleKey.Common_OfficialWebsite)]
    public SettingsControl<PresetModelProviderSelector> ModelProviderSelector =>
        new(() => new PresetModelProviderSelector(
            this,
            ServiceLocator.Resolve<AssistantCatalog>()));

    [JsonIgnore]
    [MapperIgnore]
    [DynamicLocaleKey(
        LocaleKey.Assistant_Authentication_Header,
        LocaleKey.Assistant_Authentication_Description)]
    [SettingsItem(Group = "_", IsVisibleBindingPath = nameof(HasAuthentication))]
    public SettingsControl<AssistantAuthenticationEditor> AuthenticationControl => new(() =>
        new AssistantAuthenticationEditor(
            this,
            ServiceLocator.Resolve<Settings>(),
            ServiceLocator.Resolve<IAuthenticationProviderRegistry>()));

    [JsonIgnore]
    [MapperIgnore]
    [DynamicLocaleKey(
        LocaleKey.CustomAssistant_ModelDefinitionTemplate_Header,
        LocaleKey.CustomAssistant_ModelDefinitionTemplate_Description)]
    [SettingsItem(Group = "_", DocumentUrlBindingPath = nameof(ProviderDocumentationUrl))]
    public SettingsControl<PresetModelDefinitionSelector> ModelDefinitionSelector =>
        new(() => new PresetModelDefinitionSelector(
            ServiceLocator.Resolve<IPresetModelProvider>(),
            ServiceLocator.Resolve<AssistantCatalog>(),
            this,
            ServiceLocator.Resolve<IAuthenticationProviderRegistry>()));
}

public sealed partial class AdvancedAssistantConfiguration
{
    [JsonIgnore]
    [MapperIgnore]
    [DynamicLocaleKey(LocaleKey.Assistant_Endpoint_Header, LocaleKey.Assistant_Endpoint_Description)]
    [SettingsItem(Group = "_", Index = 0, IsVisibleBindingPath = nameof(HasEditableEndpoint))]
    public SettingsControl<PreviewEndpointTextBox> PreviewEndpointControl => new(() =>
        new PreviewEndpointTextBox
        {
            MinWidth = 320d,
            [!PreviewEndpointTextBox.EndpointProperty] = CompiledBinding.Create(
                (AdvancedAssistantConfiguration configuration) => configuration.Endpoint,
                source: this,
                mode: BindingMode.TwoWay),
            [!PreviewEndpointTextBox.SchemaProperty] = CompiledBinding.Create(
                (AdvancedAssistantConfiguration configuration) => configuration.Schema,
                source: this,
                mode: BindingMode.OneWay)
        });

    [JsonIgnore]
    [MapperIgnore]
    [DynamicLocaleKey(
        LocaleKey.Assistant_Authentication_Header,
        LocaleKey.Assistant_Authentication_Description)]
    [SettingsItem(Group = "_", Classes = ["FullWidth"], Index = 2)]
    public SettingsControl<AssistantAuthenticationEditor> AuthenticationControl => new(() =>
        new AssistantAuthenticationEditor(
            this,
            ServiceLocator.Resolve<Settings>(),
            ServiceLocator.Resolve<IAuthenticationProviderRegistry>()));

    [JsonIgnore]
    [MapperIgnore]
    [DynamicLocaleKey(LocaleKey.Assistant_InputModalities_Header, LocaleKey.Assistant_InputModalities_Description)]
    [SettingsItem(Group = "_", Index = 4)]
    public SettingsControl<ModalitiesSelector> InputModalitiesSelector => new(() =>
        new ModalitiesSelector
        {
            [!ModalitiesSelector.ModalitiesProperty] = CompiledBinding.Create(
                (AdvancedAssistantConfiguration configuration) => configuration.InputModalities,
                source: this,
                mode: BindingMode.TwoWay)
        });
}
