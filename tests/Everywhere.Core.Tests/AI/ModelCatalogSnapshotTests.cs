using Everywhere.AI;

namespace Everywhere.Core.Tests.AI;

public class ModelCatalogSnapshotTests
{
    [Test]
    public void PublishedCollections_DoNotExposeMutableSourceContainers()
    {
        var definition = new ModelDefinitionTemplate
        {
            ModelId = "model",
            Name = "Model",
            SupportsToolCall = false,
            InputModalities = Modalities.Text,
            OutputModalities = Modalities.Text,
            ContextLimit = 1,
            OutputLimit = 1
        };
        var providerTemplate = new ModelProviderTemplate
        {
            Id = "provider",
            Endpoint = "https://provider.example/v1",
            Schema = ModelProviderSchema.OpenAI,
            ModelDefinitions = []
        };
        var presetDefinition = PresetModelCatalogMapping.CreateDefinition(providerTemplate, definition);
        var snapshot = ModelCatalogSnapshot<PresetModelDefinition, string>.Create(
            [KeyValuePair.Create(presetDefinition.ModelId, presetDefinition)]);
        var provider = new PresetModelProviderCatalog(
            providerTemplate,
            snapshot,
            PresetModelSourceStatus.Available,
            new HashSet<string>([definition.ModelId], StringComparer.Ordinal));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(snapshot.Definitions, Is.Not.InstanceOf<PresetModelDefinition[]>());
            Assert.That(provider.SourceModelIds, Is.Not.InstanceOf<HashSet<string>>());
        }
    }
}
