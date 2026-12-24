using Everywhere.Authentication;
using Everywhere.Cloud;

namespace Everywhere.AI;

/// <summary>
/// Provides the assistant-facing view of the official, preset, and account-overlay catalogs. It is the single place
/// that interprets catalog authority, missing source entries, unavailable external auth providers, and the fallback row
/// for a persisted selection that is no longer listed.
/// </summary>
public sealed class AssistantCatalog(
    IPresetModelProvider presetModels,
    IOfficialModelProvider officialModels,
    IAuthenticationProviderRegistry authProviders)
{
    /// <summary>
    /// Exposes the underlying preset model provider so UI controls sharing this catalog can observe updates.
    /// </summary>
    internal IPresetModelProvider PresetModels => presetModels;

    /// <summary>
    /// Resolves the selected model without constructing presentation rows for a selector.
    /// </summary>
    public AssistantModelResolution ResolveModel(AssistantConfiguration configuration)
    {
        lock (configuration)
        {
            return ResolveModelCore(configuration);
        }
    }

    /// <summary>
    /// Finds the first catalog model that provides a requested system-task specialization.
    /// </summary>
    public AssistantModelResolution ResolveSpecializedModel(AssistantConfiguration configuration, ModelSpecializations specialization)
    {
        lock (configuration)
        {
            return configuration switch
            {
                OfficialAssistantConfiguration => ResolveOfficialSpecializedModel(specialization),
                PresetAssistantConfiguration preset => ResolvePresetSpecializedModel(preset, specialization),
                _ => AssistantModelResolution.Empty
            };
        }
    }

    public AssistantCatalogSelection Resolve(AssistantConfiguration configuration)
    {
        lock (configuration)
        {
            return configuration switch
            {
                OfficialAssistantConfiguration official => ResolveOfficial(official),
                PresetAssistantConfiguration preset => ResolvePreset(preset),
                _ => AssistantCatalogSelection.Empty
            };
        }
    }

    public ModelAvailability EvaluateAvailability(AssistantConfiguration configuration, DateOnly today)
    {
        lock (configuration)
        {
            var resolution = ResolveModelCore(configuration);
            if (resolution.ProviderUnavailable && !configuration.ModelId.IsNullOrWhiteSpace())
            {
                return new ModelAvailability(ModelAvailabilityKind.ProviderUnavailable, configuration.ModelId, null);
            }

            if (resolution.SignInRequired && !configuration.ModelId.IsNullOrWhiteSpace())
            {
                return new ModelAvailability(ModelAvailabilityKind.SignInRequired, configuration.ModelId, null);
            }

            if (!resolution.CatalogIsAuthoritative)
            {
                return new ModelAvailability(ModelAvailabilityKind.None, configuration.ModelId, configuration.DeprecationDate);
            }

            return ModelAvailability.Evaluate(
                configuration,
                resolution.Model,
                resolution.MissingIsAuthoritative,
                today);
        }
    }

    /// <summary>
    /// Observes availability for one fixed configuration instance.
    /// </summary>
    public ModelAvailabilityObservation ObserveAvailability(AssistantConfiguration configuration) =>
        new(this, configuration, presetModels, officialModels, authProviders);

    public void ApplyPresetProvider(PresetAssistantConfiguration configuration, ModelProviderTemplate provider)
    {
        lock (configuration)
        {
            var effectiveProvider = presetModels.Catalog.GetProviderTemplate(provider.Id) ?? provider;
            if (configuration.ProviderId != effectiveProvider.Id)
            {
                if (effectiveProvider.Schema == ModelProviderSchema.Ollama)
                {
                    configuration.SelectNoAuthentication();
                }
                else
                {
                    configuration.SelectApiKeyAuthentication(Guid.Empty);
                }
            }

            configuration.ProviderId = effectiveProvider.Id;
            configuration.CatalogProviderTemplate = effectiveProvider;
            configuration.Endpoint = effectiveProvider.Endpoint;
            configuration.Schema = effectiveProvider.Schema;
            configuration.DefaultOpenAIReasoningToggleFormat = effectiveProvider.OpenAIReasoningToggleFormat;
            SyncAuthenticationCapabilities(configuration);

            var resolution = ResolvePresetCatalog(configuration);
            var selected = SelectPresetProviderDefaultModel(resolution.Definitions);
            if (selected is not null)
            {
                configuration.Schema = selected.Schema;
                configuration.Endpoint = selected.Endpoint;
                configuration.DefaultOpenAIReasoningToggleFormat = selected.OpenAIReasoningToggleFormat;
            }

            configuration.Apply(selected?.Model);
        }
    }

    private static PresetModelDefinition? SelectPresetProviderDefaultModel(IReadOnlyList<PresetModelDefinition> models)
    {
        var defaultModel = models.AsValueEnumerable().FirstOrDefault(static model => model.Model is { IsDefault: true, DeprecationDate: null });
        var newestGeneralModel = models.AsValueEnumerable().FirstOrDefault(static model =>
            model.Model.DeprecationDate is null &&
            model.Model.Specializations == ModelSpecializations.Default);
        var newestModel = newestGeneralModel ?? models.AsValueEnumerable().FirstOrDefault(static model => model.Model.DeprecationDate is null);
        if (newestModel is null) return models.AsValueEnumerable().FirstOrDefault();
        if (defaultModel is null) return newestModel;

        // Live catalogs (such as models.dev) sort newest ReleaseDate first; prefer a newer live release
        // over a hardcoded template default so newly launched generations are selected automatically.
        return newestModel.Model.ReleaseDate is { } newestDate && (defaultModel.Model.ReleaseDate is not { } defaultDate || newestDate > defaultDate)
            ? newestModel
            : defaultModel;
    }

    public bool Synchronize(AssistantConfiguration configuration)
    {
        lock (configuration)
        {
            if (configuration is UserAssistantConfiguration userConfig)
            {
                SyncAuthenticationCapabilities(userConfig);
            }

            if (configuration is PresetAssistantConfiguration presetConfig)
            {
                presetConfig.CatalogProviderTemplate = presetModels.Catalog.GetProviderTemplate(presetConfig.ProviderId);
            }

            var current = ResolveModelCore(configuration);
            if (current.Model is not { } model || current.Schema is not { } schema) return false;

            configuration.Schema = schema;
            configuration.DefaultOpenAIReasoningToggleFormat = current.OpenAIReasoningToggleFormat;
            configuration.Apply(model);
            if (configuration is PresetAssistantConfiguration preset) preset.Endpoint = current.Endpoint;
            return true;
        }
    }

    private void SyncAuthenticationCapabilities(UserAssistantConfiguration configuration)
    {
        if (configuration.Authentication is ExternalAuthentication ext &&
            authProviders.TryGetProvider(ext.ProviderId, out var authProvider))
        {
            configuration.AuthSupportsCustomRequestHeaders = authProvider.SupportsCustomRequestHeaders;
            configuration.AuthSupportsSamplingParameters = authProvider.SupportsSamplingParameters;
        }
        else
        {
            configuration.AuthSupportsCustomRequestHeaders = true;
            configuration.AuthSupportsSamplingParameters = true;
        }
    }

    private AssistantModelResolution ResolveModelCore(AssistantConfiguration configuration) => configuration switch
    {
        OfficialAssistantConfiguration official => ResolveOfficialModel(official),
        PresetAssistantConfiguration preset => ResolvePresetModel(preset),
        _ => AssistantModelResolution.Empty
    };

    private AssistantModelResolution ResolveOfficialModel(OfficialAssistantConfiguration configuration)
    {
        var catalog = officialModels.Catalog;
        var definition = catalog.GetDefinition(configuration.ModelId);
        var hasModelId = !configuration.ModelId.IsNullOrWhiteSpace();
        return new AssistantModelResolution(
            definition?.Model,
            definition?.Schema,
            null,
            catalog.IsAuthoritative,
            catalog.IsAuthoritative && hasModelId && definition is null,
            officialModels.AccessStatus == OfficialModelCatalogAccessStatus.SignInRequired);
    }

    private AssistantModelResolution ResolvePresetModel(PresetAssistantConfiguration configuration) =>
        ResolvePresetModel(configuration, ResolvePresetCatalog(configuration));

    private static AssistantModelResolution ResolvePresetModel(
        PresetAssistantConfiguration configuration,
        PresetCatalogView resolvedCatalog)
    {
        var definition = configuration.ModelId is { } modelId
            ? resolvedCatalog.Definitions.AsValueEnumerable().FirstOrDefault(m => string.Equals(m.ModelId, modelId, StringComparison.Ordinal))
            : null;
        var hasModelId = !configuration.ModelId.IsNullOrWhiteSpace();
        var missingIsAuthoritative = resolvedCatalog.IsFilteredByAccount
            ? resolvedCatalog.IsAuthoritative && hasModelId && definition is null
            : resolvedCatalog.IsAuthoritative && hasModelId && definition is null && resolvedCatalog.BaseProvider switch
            {
                null => true,
                { SourceStatus: PresetModelSourceStatus.Missing } => true,
                { SourceStatus: PresetModelSourceStatus.Available } when configuration.ModelId is { } selectedModelId =>
                    !resolvedCatalog.BaseProvider.SourceModelIds.Contains(selectedModelId),
                _ => false
            };

        return new AssistantModelResolution(
            definition?.Model,
            definition?.Schema ?? resolvedCatalog.Schema,
            definition?.Endpoint ?? resolvedCatalog.Endpoint,
            resolvedCatalog.IsAuthoritative,
            missingIsAuthoritative,
            resolvedCatalog.SignInRequired,
            resolvedCatalog.ProviderUnavailable,
            definition?.OpenAIReasoningToggleFormat ?? resolvedCatalog.OpenAIReasoningToggleFormat);
    }

    private AssistantModelResolution ResolveOfficialSpecializedModel(ModelSpecializations specialization)
    {
        var catalog = officialModels.Catalog;
        var definition = catalog.Definitions.AsValueEnumerable()
            .FirstOrDefault(candidate => candidate.Model.Specializations.HasFlag(specialization));
        return definition is null
            ? AssistantModelResolution.Empty
            : new AssistantModelResolution(
                definition.Model,
                definition.Schema,
                null,
                catalog.IsAuthoritative,
                false,
                officialModels.AccessStatus == OfficialModelCatalogAccessStatus.SignInRequired);
    }

    private AssistantModelResolution ResolvePresetSpecializedModel(
        PresetAssistantConfiguration configuration,
        ModelSpecializations specialization)
    {
        var resolvedCatalog = ResolvePresetCatalog(configuration);
        var definition = resolvedCatalog.Definitions.AsValueEnumerable()
            .FirstOrDefault(candidate => candidate.Model.Specializations.HasFlag(specialization));
        if (definition is null) return AssistantModelResolution.Empty;

        return new AssistantModelResolution(
            definition.Model,
            definition.Schema,
            definition.Endpoint,
            resolvedCatalog.IsAuthoritative,
            false,
            resolvedCatalog.SignInRequired,
            resolvedCatalog.ProviderUnavailable,
            definition.OpenAIReasoningToggleFormat);
    }

    private AssistantCatalogSelection ResolveOfficial(OfficialAssistantConfiguration configuration)
    {
        const string ScopeId = "official";
        var catalog = officialModels.Catalog;
        var resolution = ResolveOfficialModel(configuration);
        var items = catalog.Definitions
            .AsValueEnumerable()
            .OrderBy(static definition => definition.Model.ModelId.Split('/', 2)[0], StringComparer.OrdinalIgnoreCase)
            .ThenBy(static definition => definition.Model, ModelDefinitionComparer.Shared)
            .Select(definition => new AssistantCatalogItem(
                ScopeId,
                definition.Model,
                definition.Schema,
                null,
                false))
            .ToList();
        var catalogItem = Find(items, resolution.Model?.ModelId);
        var selectedItem = catalogItem ?? CreateFallback(ScopeId, configuration, configuration.Schema, null, OpenAIReasoningToggleFormat.Auto);
        if (catalogItem is null && selectedItem is not null) items.Insert(0, selectedItem);

        return new AssistantCatalogSelection(
            items,
            selectedItem,
            catalogItem,
            resolution.MissingIsAuthoritative);
    }

    private AssistantCatalogSelection ResolvePreset(PresetAssistantConfiguration configuration)
    {
        var resolvedCatalog = ResolvePresetCatalog(configuration);
        var resolution = ResolvePresetModel(configuration, resolvedCatalog);
        var scopeId = configuration.ProviderId ?? string.Empty;
        var items = resolvedCatalog.Definitions
            .AsValueEnumerable()
            .Select(definition => new AssistantCatalogItem(
                scopeId,
                definition.Model,
                definition.Schema,
                definition.Endpoint,
                false,
                definition.OpenAIReasoningToggleFormat))
            .ToList();
        var catalogItem = Find(items, resolution.Model?.ModelId);
        var selectedItem = catalogItem ?? CreateFallback(
            scopeId,
            configuration,
            resolvedCatalog.Schema,
            resolvedCatalog.Endpoint,
            resolvedCatalog.OpenAIReasoningToggleFormat);
        if (catalogItem is null && selectedItem is not null) items.Insert(0, selectedItem);

        return new AssistantCatalogSelection(
            items,
            selectedItem,
            catalogItem,
            resolution.MissingIsAuthoritative);
    }

    private PresetCatalogView ResolvePresetCatalog(PresetAssistantConfiguration configuration)
    {
        var baseCatalog = presetModels.Catalog;
        var baseProvider = baseCatalog.GetProvider(configuration.ProviderId);
        var providerTemplate = baseProvider?.Provider ?? configuration.ModelProviderTemplate;
        var schema = providerTemplate?.Schema ?? configuration.Schema;
        var endpoint = providerTemplate?.Endpoint ?? configuration.Endpoint ?? string.Empty;
        var toggleFormat = providerTemplate?.OpenAIReasoningToggleFormat ?? configuration.DefaultOpenAIReasoningToggleFormat;

        if (configuration.Authentication is ExternalAuthentication ext && !string.IsNullOrWhiteSpace(ext.ProviderId))
        {
            if (!authProviders.TryGetProvider(ext.ProviderId, out var authProvider))
            {
                return new PresetCatalogView(
                    Definitions: baseProvider?.Definitions ?? [],
                    Schema: schema,
                    Endpoint: endpoint,
                    OpenAIReasoningToggleFormat: toggleFormat,
                    BaseProvider: baseProvider,
                    IsAuthoritative: false,
                    SignInRequired: false,
                    ProviderUnavailable: true,
                    IsFilteredByAccount: false);
            }

            // ReSharper disable once SuspiciousTypeConversion.Global
            // For mod extension
            if (authProvider is IAccountModelCatalogProvider accountCatalog)
            {
                var state = accountCatalog.GetCatalog(GetExternalAccountId(configuration));
                var fused = MergeAccountCatalogWithPreset(state.Models, baseProvider, schema, endpoint, toggleFormat);
                return new PresetCatalogView(
                    Definitions: fused,
                    Schema: schema,
                    Endpoint: endpoint,
                    OpenAIReasoningToggleFormat: toggleFormat,
                    BaseProvider: baseProvider,
                    IsAuthoritative: state.IsAuthoritative,
                    SignInRequired: state.IsSignInRequired,
                    ProviderUnavailable: false,
                    IsFilteredByAccount: true);
            }

            var accountId = GetExternalAccountId(configuration);
            var isConnected = accountId is not null && authProvider.ListAccounts()
                .AsValueEnumerable()
                .Any(a =>
                    string.Equals(a.Id, accountId, StringComparison.Ordinal) &&
                    a.Status == AuthenticationAccountStatus.Connected);
            return new PresetCatalogView(
                Definitions: baseProvider?.Definitions ?? [],
                Schema: schema,
                Endpoint: endpoint,
                OpenAIReasoningToggleFormat: toggleFormat,
                BaseProvider: baseProvider,
                IsAuthoritative: baseCatalog.IsValidated,
                SignInRequired: !isConnected,
                ProviderUnavailable: false,
                IsFilteredByAccount: false);
        }

        return new PresetCatalogView(
            Definitions: baseProvider?.Definitions ?? [],
            Schema: schema,
            Endpoint: endpoint,
            OpenAIReasoningToggleFormat: toggleFormat,
            BaseProvider: baseProvider,
            IsAuthoritative: baseCatalog.IsValidated,
            SignInRequired: false,
            ProviderUnavailable: false,
            IsFilteredByAccount: false);
    }

    private static IReadOnlyList<PresetModelDefinition> MergeAccountCatalogWithPreset(
        IReadOnlyList<AccountModelCatalogEntry> accountModels,
        PresetModelProviderCatalog? baseProvider,
        ModelProviderSchema fallbackSchema,
        string fallbackEndpoint,
        OpenAIReasoningToggleFormat fallbackToggleFormat)
    {
        if (accountModels.Count == 0)
        {
            return [];
        }

        var merged = new List<PresetModelDefinition>(accountModels.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in accountModels)
        {
            if (string.IsNullOrWhiteSpace(entry.ModelId) || !seen.Add(entry.ModelId))
            {
                continue;
            }

            if (baseProvider is not null && baseProvider.TryGetDefinition(entry.ModelId, out var baseDefinition))
            {
                merged.Add(baseDefinition);
                continue;
            }

            var fallbackModel = entry.FallbackTemplate ?? new ModelDefinitionTemplate
            {
                ModelId = entry.ModelId,
                Name = string.IsNullOrWhiteSpace(entry.DisplayName) ? entry.ModelId : entry.DisplayName,
                SupportsToolCall = true,
                InputModalities = Modalities.Text | Modalities.Image,
                OutputModalities = Modalities.Text,
                ContextLimit = 200_000,
                OutputLimit = 32_768
            };
            merged.Add(new PresetModelDefinition(fallbackModel, fallbackSchema, fallbackEndpoint, fallbackToggleFormat));
        }

        return merged;
    }

    private static string? GetExternalAccountId(AssistantConfiguration configuration) =>
        configuration is UserAssistantConfiguration { Authentication: ExternalAuthentication ext } &&
        !string.IsNullOrWhiteSpace(ext.AccountId)
            ? ext.AccountId
            : null;

    private static AssistantCatalogItem? Find(IEnumerable<AssistantCatalogItem> items, string? modelId) =>
        modelId is null ? null : items.AsValueEnumerable().FirstOrDefault(item => item.ModelId == modelId);

    private static AssistantCatalogItem? CreateFallback(
        string scopeId,
        AssistantConfiguration configuration,
        ModelProviderSchema schema,
        string? endpoint,
        OpenAIReasoningToggleFormat toggleFormat) =>
        configuration.ModelId.IsNullOrWhiteSpace()
            ? null
            : new AssistantCatalogItem(scopeId, configuration.ToTemplate(), schema, endpoint, true, toggleFormat);

    private readonly record struct PresetCatalogView(
        IReadOnlyList<PresetModelDefinition> Definitions,
        ModelProviderSchema Schema,
        string Endpoint,
        OpenAIReasoningToggleFormat OpenAIReasoningToggleFormat,
        PresetModelProviderCatalog? BaseProvider,
        bool IsAuthoritative,
        bool SignInRequired,
        bool ProviderUnavailable,
        bool IsFilteredByAccount
    );
}

/// <summary>
/// The catalog result for one configured model. Unlike <see cref="AssistantCatalogSelection"/>,
/// this value has no selector rows or historical fallback item.
/// </summary>
public sealed record AssistantModelResolution(
    ModelDefinitionTemplate? Model,
    ModelProviderSchema? Schema,
    string? Endpoint,
    bool CatalogIsAuthoritative,
    bool MissingIsAuthoritative,
    bool SignInRequired,
    bool ProviderUnavailable = false,
    OpenAIReasoningToggleFormat OpenAIReasoningToggleFormat = OpenAIReasoningToggleFormat.Auto)
{
    public static AssistantModelResolution Empty { get; } = new(null, null, null, false, false, false);
}

/// <summary>
/// A stable ComboBox row identity. Catalog metadata may be replaced while Avalonia still finds the
/// corresponding row by scope and model id in the new ItemsSource.
/// </summary>
public sealed record AssistantCatalogItem(
    string ScopeId,
    ModelDefinitionTemplate Model,
    ModelProviderSchema Schema,
    string? Endpoint,
    bool IsFallback,
    OpenAIReasoningToggleFormat OpenAIReasoningToggleFormat = OpenAIReasoningToggleFormat.Auto)
{
    public string ModelId => Model.ModelId;

    internal bool HasSameContent(AssistantCatalogItem other) =>
        Equals(Model, other.Model) &&
        Schema == other.Schema &&
        StringComparer.Ordinal.Equals(Endpoint, other.Endpoint) &&
        IsFallback == other.IsFallback &&
        OpenAIReasoningToggleFormat == other.OpenAIReasoningToggleFormat;

    public bool Equals(AssistantCatalogItem? other) =>
        other is not null &&
        StringComparer.Ordinal.Equals(ScopeId, other.ScopeId) &&
        StringComparer.Ordinal.Equals(ModelId, other.ModelId);

    public override int GetHashCode() => HashCode.Combine(
        StringComparer.Ordinal.GetHashCode(ScopeId),
        StringComparer.Ordinal.GetHashCode(ModelId));

    public override string ToString() => Model.ToString();
}

public sealed record AssistantCatalogSelection(
    IReadOnlyList<AssistantCatalogItem> Items,
    AssistantCatalogItem? SelectedItem,
    AssistantCatalogItem? CatalogItem,
    bool MissingIsAuthoritative)
{
    public static AssistantCatalogSelection Empty { get; } = new([], null, null, false);

    public bool IsSelectedModelUnavailable => MissingIsAuthoritative && SelectedItem?.IsFallback == true;

    public AssistantCatalogSelection PreserveItems(IReadOnlyList<AssistantCatalogItem> currentItems)
    {
        if (Items.Count == 0 || currentItems.Count != Items.Count)
        {
            return this;
        }

        for (var index = 0; index < Items.Count; index++)
        {
            if (!Items[index].HasSameContent(currentItems[index]))
            {
                return this;
            }
        }

        var selectedItem = SelectedItem is null ? null : currentItems.FirstOrDefault(item => item.Equals(SelectedItem));
        var catalogItem = CatalogItem is null ? null : currentItems.FirstOrDefault(item => item.Equals(CatalogItem));
        return this with
        {
            Items = currentItems,
            SelectedItem = selectedItem,
            CatalogItem = catalogItem
        };
    }
}
