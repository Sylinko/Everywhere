using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;

namespace Everywhere.AI;

public enum PresetModelSourceStatus
{
    Unknown,
    Available,
    Missing,
    Unmappable
}

/// <summary>
/// Describes a materialized preset catalog model together with its effective connection profile.
/// </summary>
public sealed record PresetModelDefinition(
    ModelDefinitionTemplate Model,
    ModelConnectionProfile Connection)
{
    public string ModelId => Model.ModelId;

    public ModelProviderSchema Schema => Connection.Schema;

    public string Endpoint => Connection.Endpoint;

    public OpenAIReasoningToggleFormat OpenAIReasoningToggleFormat => Connection.OpenAIReasoningToggleFormat;
}

public sealed class PresetModelProviderCatalog(
    PresetProvider provider,
    ModelCatalogSnapshot<PresetModelDefinition, string> definitions,
    PresetModelSourceStatus sourceStatus,
    IReadOnlySet<string> sourceModelIds)
{
    public PresetProvider Provider { get; } = provider;

    public string ProviderId => Provider.Id;

    public IReadOnlyList<PresetModelDefinition> Definitions => DefinitionSnapshot.Definitions;

    public PresetModelSourceStatus SourceStatus { get; } = sourceStatus;

    public IReadOnlySet<string> SourceModelIds { get; } = sourceModelIds.ToFrozenSet(StringComparer.Ordinal);

    public ModelCatalogSnapshot<PresetModelDefinition, string> DefinitionSnapshot { get; } = definitions;

    public bool TryGetDefinition(string modelId, [NotNullWhen(true)] out PresetModelDefinition? definition) =>
        DefinitionSnapshot.TryGetDefinition(modelId, out definition);
}

public sealed class PresetModelCatalog
{
    public bool IsValidated { get; }

    public IReadOnlyList<PresetProvider> Providers { get; }

    public static PresetModelCatalog Empty { get; } = new([], false);

    private readonly FrozenDictionary<string, PresetModelProviderCatalog> _providersById;

    public PresetModelCatalog(IEnumerable<PresetModelProviderCatalog> providers, bool isValidated)
    {
        IsValidated = isValidated;
        var ordered = providers.ToArray();
        Providers = [.. ordered.Select(static provider => provider.Provider)];
        _providersById = ordered.ToFrozenDictionary(static provider => provider.ProviderId, StringComparer.Ordinal);
    }

    public PresetModelProviderCatalog? GetProvider(string? providerId) =>
        providerId is not null && _providersById.TryGetValue(providerId, out var provider) ? provider : null;

    public PresetProvider? GetPresetProvider(string? providerId) =>
        GetProvider(providerId)?.Provider;

    public IReadOnlyList<PresetModelDefinition> GetDefinitions(string? providerId) =>
        GetProvider(providerId)?.Definitions ?? [];
}
