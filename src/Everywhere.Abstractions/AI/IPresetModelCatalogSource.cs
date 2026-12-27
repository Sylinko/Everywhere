using System.ComponentModel;
using Everywhere.Collections;
using Everywhere.Common;

namespace Everywhere.AI;

/// <summary>
/// Unmaterialized catalog model entry carrying optional per-model connection overrides and
/// preserving whether specializations were explicitly declared by the source.
/// </summary>
public sealed record PresetCatalogModelEntry(
    ModelDefinitionTemplate Model,
    ModelConnectionOverrides ConnectionOverrides = default,
    ModelSpecializations? ExplicitSpecializations = null
);

/// <summary>
/// Replaces the unmaterialized model entries for a <see cref="PresetModelCatalogSource.ModelsDev"/> provider.
/// </summary>
public sealed record PresetProviderModelsReplacement(
    IReadOnlyList<PresetCatalogModelEntry> Models,
    PresetModelSourceStatus SourceStatus,
    IReadOnlySet<string> SourceModelIds,
    bool ShouldReplaceModels = true
);

/// <summary>
/// Describes metadata, visibility, and model overrides contributed by the cloud preset catalog for one provider.
/// </summary>
public sealed record CloudPresetProviderPatch(
    string Id,
    PresetModelCatalogSource? CatalogSource = null,
    bool? IsHidden = null,
    IDynamicLocaleKey? DisplayNameKey = null,
    string? GroupId = null,
    IDynamicLocaleKey? GroupDisplayNameKey = null,
    IDynamicLocaleKey? VariantDisplayNameKey = null,
    ValueArray<string>? SearchKeywords = null,
    string? LightIconUrl = null,
    string? DarkIconUrl = null,
    ModelConnectionOverrides ConnectionOverrides = default,
    string? OfficialWebsiteUrl = null,
    string? ApiKeyUrl = null,
    string? DocumentationUrl = null,
    IDynamicLocaleKey? BadgeKey = null,
    int? Order = null,
    IReadOnlyList<PresetCatalogModelEntry>? Models = null,
    bool HasAuthoritativeModels = false,
    IReadOnlySet<string>? SourceModelIds = null
);

/// <summary>
/// Immutable contribution published by one <see cref="IPresetModelCatalogSource"/>.
/// </summary>
public sealed record PresetModelCatalogContribution(
    bool IsValidated,
    IReadOnlyDictionary<string, PresetProviderModelsReplacement>? ProviderReplacements = null,
    IReadOnlyList<CloudPresetProviderPatch>? CloudPatches = null
)
{
    public static PresetModelCatalogContribution Empty { get; } = new(false);
}

/// <summary>
/// Pluggable data source merged by the host preset model catalog provider.
/// Publications may arrive from a background thread; UI consumers marshal at their boundary.
/// </summary>
public interface IPresetModelCatalogSource : INotifyPropertyChanged
{
    bool IsRefreshing { get; }

    PresetModelCatalogContribution Contribution { get; }

    event EventHandler? CatalogChanged;

    Task InitializeAsync(CancellationToken cancellationToken);

    Task RefreshAsync(IExceptionHandler? exceptionHandler = null, CancellationToken cancellationToken = default);
}
