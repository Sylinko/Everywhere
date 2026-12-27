using Everywhere.Collections;

namespace Everywhere.AI;

/// <summary>
/// Identifies the authoritative source responsible for populating a preset provider's models.
/// </summary>
public enum PresetModelCatalogSource
{
    ModelsDev,
    Cloud
}

/// <summary>
/// Immutable runtime metadata describing one preset model provider.
/// Uses structural value equality so catalog updates to non-ID metadata propagate naturally to UI bindings.
/// </summary>
public sealed record PresetProvider
{
    /// <summary>
    /// Unique identifier for the preset provider.
    /// </summary>
    public required string Id { get; init; }

    /// <summary>
    /// Localized display name shown in provider selection UI.
    /// </summary>
    public IDynamicLocaleKey DisplayNameKey { get; init; } = DirectLocaleKey.Empty;

    /// <summary>
    /// Optional brand group identifier used by provider selectors to group regional or plan variants together.
    /// Defaults to <see cref="Id"/> when omitted.
    /// </summary>
    public string? GroupId { get; init; }

    /// <summary>
    /// Optional localized display name for the brand group. Defaults to <see cref="DisplayNameKey"/> when omitted.
    /// </summary>
    public IDynamicLocaleKey? GroupDisplayNameKey { get; init; }

    /// <summary>
    /// Optional localized short label distinguishing variants within a brand group (e.g., China, International, Token Plan).
    /// </summary>
    public IDynamicLocaleKey? VariantDisplayNameKey { get; init; }

    /// <summary>
    /// Optional lightweight badge displayed next to the provider name (for example, Sponsor).
    /// </summary>
    public IDynamicLocaleKey? BadgeKey { get; init; }

    /// <summary>
    /// Identifies which catalog source manages this provider's model list and remote updates.
    /// </summary>
    public PresetModelCatalogSource CatalogSource { get; init; } = PresetModelCatalogSource.ModelsDev;

    /// <summary>
    /// Optional additional search keywords for filtering in the provider selector.
    /// </summary>
    public ValueArray<string> SearchKeywords { get; init; }

    /// <summary>
    /// Gets the effective brand group identifier.
    /// </summary>
    public string EffectiveGroupId => GroupId ?? Id;

    /// <summary>
    /// Gets the effective brand group display name key.
    /// </summary>
    public IDynamicLocaleKey EffectiveGroupDisplayNameKey => GroupDisplayNameKey ?? DisplayNameKey;

    /// <summary>
    /// Icon displayed next to the provider's name in light theme.
    /// </summary>
    public string? LightIconUrl { get; init; }

    /// <summary>
    /// Icon displayed next to the provider's name in dark theme.
    /// </summary>
    public string? DarkIconUrl { get; init; }

    /// <summary>
    /// Default connection profile inherited by models that do not declare per-model overrides.
    /// </summary>
    public required ModelConnectionProfile DefaultConnection { get; init; }

    /// <summary>
    /// Gets the default API endpoint URL from <see cref="DefaultConnection"/>.
    /// </summary>
    public string Endpoint => DefaultConnection.Endpoint;

    /// <summary>
    /// Gets the default protocol schema from <see cref="DefaultConnection"/>.
    /// </summary>
    public ModelProviderSchema Schema => DefaultConnection.Schema;

    /// <summary>
    /// Gets the default OpenAI reasoning toggle format from <see cref="DefaultConnection"/>.
    /// </summary>
    public OpenAIReasoningToggleFormat OpenAIReasoningToggleFormat => DefaultConnection.OpenAIReasoningToggleFormat;

    /// <summary>
    /// Official website URL for the model provider, if available.
    /// </summary>
    public string? OfficialWebsiteUrl { get; init; }

    /// <summary>
    /// Direct URL where users can create or manage API keys for this provider, if available.
    /// </summary>
    public string? ApiKeyUrl { get; init; }

    /// <summary>
    /// Documentation URL for the model provider, if available.
    /// </summary>
    public string? DocumentationUrl { get; init; }

    /// <summary>
    /// Timeout for each request to the provider, in seconds.
    /// </summary>
    public int RequestTimeoutSeconds { get; init; } = 20;
}
