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
        var providerTemplate = new PresetProvider
        {
            Id = "provider",
            DefaultConnection = new ModelConnectionProfile(ModelProviderSchema.OpenAI, "https://provider.example/v1")
        };
        var presetDefinition = PresetModelCatalogMapping.MaterializeDefinition(
            providerTemplate,
            new PresetCatalogModelEntry(definition));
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
