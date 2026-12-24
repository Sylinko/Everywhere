using System.ComponentModel;
using Everywhere.Common;

namespace Everywhere.AI;

/// <summary>
/// Represents an optional per-model connection override declared by a provider template.
/// </summary>
public sealed record PresetModelOverride(
    ModelProviderSchema? Schema = null,
    string? Endpoint = null,
    OpenAIReasoningToggleFormat? OpenAIReasoningToggleFormat = null
);

/// <summary>
/// Represents a single model entry contributed by a cloud preset catalog patch.
/// </summary>
public sealed record CloudPresetModelEntry(
    ModelDefinitionTemplate Model,
    ModelProviderSchema? Schema = null,
    string? Endpoint = null,
    OpenAIReasoningToggleFormat? OpenAIReasoningToggleFormat = null
);

/// <summary>
/// Describes metadata, visibility, and model overrides contributed by the cloud preset catalog for one provider.
/// </summary>
public sealed record CloudPresetProviderPatch(
    string Id,
    PresetModelCatalogSource? CatalogSource = null,
    bool? Hidden = null,
    IDynamicLocaleKey? DisplayNameKey = null,
    string? GroupId = null,
    IDynamicLocaleKey? GroupDisplayNameKey = null,
    IDynamicLocaleKey? VariantDisplayNameKey = null,
    string[]? SearchKeywords = null,
    string? LightIconUrl = null,
    string? DarkIconUrl = null,
    string? Endpoint = null,
    string? OfficialWebsiteUrl = null,
    string? ApiKeyUrl = null,
    string? DocumentationUrl = null,
    ModelProviderSchema? Schema = null,
    OpenAIReasoningToggleFormat? OpenAIReasoningToggleFormat = null,
    IDynamicLocaleKey? BadgeKey = null,
    int? Order = null,
    IReadOnlyList<CloudPresetModelEntry>? Models = null,
    bool HasAuthoritativeModels = false,
    IReadOnlySet<string>? SourceModelIds = null
);

/// <summary>
/// Immutable contribution published by one <see cref="IPresetModelCatalogSource"/>.
/// </summary>
public sealed record PresetModelCatalogContribution(
    bool IsValidated,
    IReadOnlyDictionary<string, PresetModelProviderCatalog>? ProviderReplacements = null,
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
