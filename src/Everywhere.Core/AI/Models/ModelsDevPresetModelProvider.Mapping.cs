namespace Everywhere.AI;

partial class ModelsDevPresetModelProvider
{
    private static PreparedCatalog ConvertCatalog(Dictionary<string, ModelsDevProvider> providers)
    {
        var result = new Dictionary<string, PreparedProvider>(StringComparer.Ordinal);
        foreach (var local in PresetModelTemplates.Providers)
        {
            if (local.CatalogSource != PresetModelCatalogSource.ModelsDev)
            {
                continue;
            }

            if (!providers.TryGetValue(local.Id, out var provider))
            {
                result[local.Id] = new PreparedProvider(PresetModelSourceStatus.Missing, [], new HashSet<string>(StringComparer.Ordinal));
                continue;
            }

            if (provider.Models is null)
            {
                result[local.Id] = new PreparedProvider(PresetModelSourceStatus.Unmappable, [], new HashSet<string>(StringComparer.Ordinal));
                continue;
            }

            var definitions = new List<ModelDefinitionTemplate>();
            var seenModels = new HashSet<string>(StringComparer.Ordinal);
            var knownIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (entryId, source) in provider.Models)
            {
                knownIds.Add(entryId);
                if (source.Id is { } id) knownIds.Add(id);
                var policy = local.ModelDefinitions.FirstOrDefault(model => model.ModelId == source.Id);
                var model = PresetModelCatalogMapping.ConvertCatalogModel(source, policy);
                if (model is null || !seenModels.Add(model.ModelId)) continue;
                definitions.Add(model);
            }

            if (definitions.Count == 0)
            {
                // An explicit empty model map is authoritative; entries all rejected as malformed are not.
                var status = provider.Models.Count == 0 ? PresetModelSourceStatus.Available : PresetModelSourceStatus.Unmappable;
                result[local.Id] = new PreparedProvider(status, [], knownIds);
                continue;
            }

            definitions.Sort(ModelDefinitionComparer.Shared);
            if (!definitions.Any(static model => model.IsDefault)) definitions[0] = definitions[0] with { IsDefault = true };

            var resolved = definitions
                .Select(model => PresetModelCatalogMapping.CreateDefinition(local, model))
                .ToArray();
            result[local.Id] = new PreparedProvider(PresetModelSourceStatus.Available, resolved, knownIds);
        }

        return result.Values.All(static provider => provider.SourceStatus is PresetModelSourceStatus.Missing or PresetModelSourceStatus.Unmappable) ?
            throw new InvalidDataException("No supported chat models in catalog.") :
            new PreparedCatalog(result);
    }
}
