using Avalonia.Headless.NUnit;
using Everywhere.AI;
using Everywhere.Authentication;
using Everywhere.Cloud;
using Everywhere.Common;
using Everywhere.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Everywhere.Core.Tests.AI;

public class AssistantCatalogTests
{
    [AvaloniaTest]
    public async Task Synchronizer_WhenOfficialCatalogChanges_UpdatesFutureConfigurationAndPreservesExistingSnapshot()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var settings = new Settings(services);
        var assistant = new CustomAssistant
        {
            Configuration = new OfficialAssistantConfiguration
            {
                ModelId = "model",
                ContextLimit = 100,
                Schema = ModelProviderSchema.OpenAI
            }
        };
        assistant.OpenAIOptions.SelectedReasoningEffort = "high";
        assistant.OpenAIOptions.Temperature = "0.4";
        settings.Model.CustomAssistants.Add(assistant);

        var preset = Substitute.For<IPresetModelProvider>();
        preset.Catalog.Returns(PresetModelCatalog.Empty);
        var official = Substitute.For<IOfficialModelProvider>();
        var officialCatalog = CreateOfficialCatalog(CreateOfficialDefinition(200, ModelProviderSchema.OpenAIResponses));
        official.Catalog.Returns(_ => officialCatalog);
        var authRegistry = new AuthenticationProviderRegistry();
        var catalog = new AssistantCatalog(preset, official, authRegistry);
        using var synchronizer = new AssistantCatalogSynchronizer(settings, catalog, preset, official, authRegistry);

        await ((IAsyncInitializer)synchronizer).InitializeAsync(CancellationToken.None);
        var requestSnapshot = AssistantSnapshotMapper.Copy(assistant.Configuration);
        officialCatalog = CreateOfficialCatalog(CreateOfficialDefinition(300, ModelProviderSchema.Anthropic));
        official.CatalogChanged += Raise.Event<EventHandler>(official, EventArgs.Empty);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(assistant.Configuration.ContextLimit, Is.EqualTo(300));
            Assert.That(assistant.Configuration.Schema, Is.EqualTo(ModelProviderSchema.Anthropic));
            Assert.That(assistant.OpenAIOptions.SelectedReasoningEffort, Is.EqualTo("high"));
            Assert.That(assistant.Configuration.DefaultReasoningEffortValues, Is.EqualTo(new[] { "low", "high" }));
            Assert.That(assistant.AnthropicOptions.ResolveReasoningEffort(assistant.Configuration), Is.EqualTo("high"));
            Assert.That(assistant.OpenAIOptions.Temperature, Is.EqualTo("0.4"));
            Assert.That(requestSnapshot.ContextLimit, Is.EqualTo(200));
            Assert.That(requestSnapshot.Schema, Is.EqualTo(ModelProviderSchema.OpenAIResponses));
        }

        officialCatalog = CreateOfficialCatalog();
        official.CatalogChanged += Raise.Event<EventHandler>(official, EventArgs.Empty);
        Assert.That(assistant.Configuration.ContextLimit, Is.EqualTo(300));
    }

    [AvaloniaTest]
    public async Task Synchronizer_WhenConfigurationIsReplaced_AppliesMatchingPresetDefinition()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var settings = new Settings(services);
        var assistant = new CustomAssistant();
        settings.Model.CustomAssistants.Add(assistant);

        var preset = Substitute.For<IPresetModelProvider>();
        var model = CreateModel(64000);
        preset.Catalog.Returns(CreatePresetCatalog("deepseek", model));
        var official = Substitute.For<IOfficialModelProvider>();
        official.Catalog.Returns(OfficialModelCatalog.Empty);
        var authRegistry = new AuthenticationProviderRegistry();
        var catalog = new AssistantCatalog(preset, official, authRegistry);
        using var synchronizer = new AssistantCatalogSynchronizer(settings, catalog, preset, official, authRegistry);
        await ((IAsyncInitializer)synchronizer).InitializeAsync(CancellationToken.None);

        var apiKey = Guid.CreateVersion7();
        var presetConfig = new PresetAssistantConfiguration
        {
            ProviderId = "deepseek",
            ModelId = model.ModelId,
            Authentication = new ApiKeyAuthentication { ApiKeyId = apiKey }
        };
        assistant.Configuration = presetConfig;

        var provider = PresetModelTemplates.Providers.Single(template => template.Id == "deepseek");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(presetConfig.ContextLimit, Is.EqualTo(64000));
            Assert.That(presetConfig.Schema, Is.EqualTo(provider.Schema));
            Assert.That(presetConfig.Endpoint, Is.EqualTo(provider.Endpoint));
            Assert.That(presetConfig.GetApiKeyId(), Is.EqualTo(apiKey));
            Assert.That(presetConfig.DefaultReasoningEffortValues, Is.EqualTo(new[] { "low", "high" }));
        }
    }

    [Test]
    public async Task Synchronizer_WhenCatalogChangesInBackground_AppliesConfigurationWithoutUiDispatch()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var settings = new Settings(services);
        var assistant = new CustomAssistant
        {
            Configuration = new OfficialAssistantConfiguration { ModelId = "model" }
        };
        settings.Model.CustomAssistants.Add(assistant);

        var preset = Substitute.For<IPresetModelProvider>();
        preset.Catalog.Returns(PresetModelCatalog.Empty);
        var official = Substitute.For<IOfficialModelProvider>();
        var officialCatalog = CreateOfficialCatalog(CreateOfficialDefinition(200, ModelProviderSchema.OpenAI));
        official.Catalog.Returns(_ => officialCatalog);
        var authRegistry = new AuthenticationProviderRegistry();
        using var synchronizer = new AssistantCatalogSynchronizer(
            settings,
            new AssistantCatalog(preset, official, authRegistry),
            preset,
            official,
            authRegistry);
        await ((IAsyncInitializer)synchronizer).InitializeAsync(CancellationToken.None);

        officialCatalog = CreateOfficialCatalog(CreateOfficialDefinition(300, ModelProviderSchema.Anthropic));
        await Task.Run(() => official.CatalogChanged += Raise.Event<EventHandler>(official, EventArgs.Empty));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(assistant.Configuration.ContextLimit, Is.EqualTo(300));
            Assert.That(assistant.Configuration.Schema, Is.EqualTo(ModelProviderSchema.Anthropic));
            Assert.That(assistant.Configuration.DefaultReasoningEffortValues, Is.EqualTo(new[] { "low", "high" }));
        }
    }

    private static OfficialModelCatalog CreateOfficialCatalog(params OfficialModelDefinition[] definitions) =>
        new(
            ModelCatalogSnapshot<OfficialModelDefinition, string>.Create(
                definitions.Select(static definition => KeyValuePair.Create(definition.Model.ModelId, definition))),
            true);

    private static OfficialModelDefinition CreateOfficialDefinition(int contextLimit, ModelProviderSchema schema) =>
        new(CreateModel(contextLimit), schema);

    private static ModelDefinitionTemplate CreateModel(int contextLimit) => new()
    {
        ModelId = "model",
        Name = "Model",
        SupportsToolCall = true,
        InputModalities = Modalities.Text,
        OutputModalities = Modalities.Text,
        ContextLimit = contextLimit,
        OutputLimit = 4096,
        ReasoningEffortValues = ["low", "high"]
    };

    private static PresetModelCatalog CreatePresetCatalog(
        string providerId,
        params ModelDefinitionTemplate[] definitions)
    {
        var provider = PresetModelTemplates.Providers.Single(template => template.Id == providerId);
        return new PresetModelCatalog(
            [new PresetModelProviderCatalog(
                provider,
                ModelCatalogSnapshot<PresetModelDefinition, string>.Create(
                    definitions.Select(definition => KeyValuePair.Create(
                        definition.ModelId,
                        PresetModelCatalogMapping.MaterializeDefinition(provider, new PresetCatalogModelEntry(definition))))),
                PresetModelSourceStatus.Available,
                definitions.Select(static definition => definition.ModelId).ToHashSet(StringComparer.Ordinal))],
            true);
    }
}
