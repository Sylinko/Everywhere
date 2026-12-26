using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Everywhere.Common;
using Microsoft.Extensions.Logging;

namespace Everywhere.AI;

/// <summary>
/// Aggregates built-in provider templates with all registered <see cref="IPresetModelCatalogSource"/>
/// implementations (such as <c>models.dev</c> and <c>everywhere-cloud</c>) into one unified preset catalog.
/// </summary>
public sealed partial class CompositePresetModelProvider : ObservableObject, IPresetModelProvider, IAsyncInitializer, IDisposable
{
    public PresetModelCatalog Catalog => Volatile.Read(ref _catalog);

    [ObservableProperty]
    public partial bool IsRefreshing { get; private set; }

    public event EventHandler? CatalogChanged;

    private readonly IPresetModelCatalogSource[] _sources;
    private readonly ILogger<CompositePresetModelProvider>? _logger;
    private readonly Lock _mergeLock = new();
    private PresetModelCatalog _catalog;
    private int _disposeState;

    public CompositePresetModelProvider(
        IEnumerable<IPresetModelCatalogSource> sources,
        ILogger<CompositePresetModelProvider>? logger = null)
    {
        _sources = [.. sources];
        _logger = logger;
        _catalog = BuildCatalog(previous: null);

        foreach (var source in _sources)
        {
            source.CatalogChanged += HandleSourceCatalogChanged;
            source.PropertyChanged += HandleSourcePropertyChanged;
        }

        UpdateIsRefreshing();
    }

    #region IAsyncInitializer

    /// <inheritdoc />
    static AsyncInitializerIndex IAsyncInitializer.Index => AsyncInitializerIndex.Network + 1;

    /// <inheritdoc />
    public Task InitializeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Volatile.Read(ref _disposeState) != 0
            ? Task.CompletedTask
            : Task.WhenAll(_sources.Select(source => source.InitializeAsync(cancellationToken)));
    }

    #endregion

    /// <inheritdoc />
    public async Task RefreshAsync(IExceptionHandler? exceptionHandler = null, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposeState) != 0 || _sources.Length == 0) return;

        await Task.WhenAll(_sources.Select(source => source.RefreshAsync(exceptionHandler, cancellationToken))).ConfigureAwait(false);
    }

    private void HandleSourceCatalogChanged(object? sender, EventArgs e)
    {
        if (Volatile.Read(ref _disposeState) != 0) return;

        lock (_mergeLock)
        {
            var updated = BuildCatalog(Volatile.Read(ref _catalog));
            Volatile.Write(ref _catalog, updated);
        }

        OnPropertyChanged(nameof(Catalog));
        RaiseCatalogChanged();
    }

    private void RaiseCatalogChanged()
    {
        if (CatalogChanged is not { } subscribers) return;

        foreach (var handler in subscribers.GetInvocationList().Cast<EventHandler>())
        {
            try
            {
                handler(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Preset model catalog subscriber failed");
            }
        }
    }

    private void HandleSourcePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(IPresetModelCatalogSource.IsRefreshing))
        {
            UpdateIsRefreshing();
        }
    }

    private void UpdateIsRefreshing()
    {
        IsRefreshing = _sources.Any(static source => source.IsRefreshing);
    }

    private PresetModelCatalog BuildCatalog(PresetModelCatalog? previous)
    {
        var entries = new Dictionary<string, MutableProviderEntry>(StringComparer.Ordinal);
        var defaultOrder = 0;
        foreach (var template in PresetModelTemplates.Providers)
        {
            var initial = ModelsDevPresetModelProvider.CreateInitialProviderCatalog(template);
            entries[template.Id] = new MutableProviderEntry(
                template,
                defaultOrder++,
                isHidden: false,
                initial.Definitions,
                PresetModelSourceStatus.Unknown,
                new HashSet<string>(StringComparer.Ordinal),
                baseTemplate: template);
        }

        var isAnySourceValidated = false;
        var contributions = _sources.Select(static source => source.Contribution).ToArray();

        // Pass 1: apply models.dev-style provider replacements without touching cloud-managed providers.
        foreach (var contribution in contributions)
        {
            if (contribution.IsValidated) isAnySourceValidated = true;
            if (contribution.ProviderReplacements is not { Count: > 0 } replacements) continue;

            foreach (var (providerId, replacement) in replacements)
            {
                if (!entries.TryGetValue(providerId, out var existing)) continue;
                if (existing.Template.CatalogSource != PresetModelCatalogSource.ModelsDev) continue;

                existing.Definitions = replacement.Definitions;
                existing.SourceStatus = replacement.SourceStatus;
                existing.SourceModelIds = replacement.SourceModelIds;
            }
        }

        // Pass 2: apply first-party cloud patches (new relay providers, metadata/endpoint updates, hidden flags, and per-model overrides).
        // Transport safety (public HTTPS only) is enforced by CloudPresetModelCatalogSource.
        foreach (var contribution in contributions)
        {
            if (contribution.CloudPatches is not { Count: > 0 } patches) continue;

            foreach (var patch in patches)
            {
                if (string.IsNullOrWhiteSpace(patch.Id)) continue;

                if (!entries.TryGetValue(patch.Id, out var existing))
                {
                    if (patch.Hidden == true) continue;

                    var created = TryCreateProviderTemplate(patch);
                    if (created is null) continue;

                    var isAuthoritative = contribution.IsValidated && patch.HasAuthoritativeModels;
                    entries[patch.Id] = new MutableProviderEntry(
                        created,
                        patch.Order ?? defaultOrder++,
                        isHidden: false,
                        BuildCloudDefinitions(created, patch, existingPolicyModels: null),
                        isAuthoritative ? PresetModelSourceStatus.Available : PresetModelSourceStatus.Unknown,
                        isAuthoritative
                            ? patch.SourceModelIds ?? new HashSet<string>(StringComparer.Ordinal)
                            : new HashSet<string>(StringComparer.Ordinal),
                        baseTemplate: null);
                    continue;
                }

                var mergedTemplate = MergeTemplate(existing.Template, patch);
                existing.Template = mergedTemplate;
                if (patch.Order is { } order) existing.Order = order;
                if (patch.Hidden is { } hidden) existing.IsHidden = hidden;

                if (patch.Models is null)
                {
                    existing.Definitions = ReapplyProviderDefaults(existing.Definitions, mergedTemplate);
                    continue;
                }

                if (!patch.HasAuthoritativeModels)
                {
                    // Retain fallback/previous definitions when every entry in a non-empty cloud model map failed mapping.
                    existing.SourceStatus = contribution.IsValidated ? PresetModelSourceStatus.Unmappable : PresetModelSourceStatus.Unknown;
                    if (contribution.IsValidated && patch.SourceModelIds is { } knownIds)
                    {
                        existing.SourceModelIds = knownIds;
                    }

                    continue;
                }

                existing.Definitions = BuildCloudDefinitions(mergedTemplate, patch, existing.BaseTemplate?.ModelDefinitions);
                existing.SourceStatus = contribution.IsValidated ? PresetModelSourceStatus.Available : PresetModelSourceStatus.Unknown;
                existing.SourceModelIds = contribution.IsValidated
                    ? patch.SourceModelIds ?? new HashSet<string>(StringComparer.Ordinal)
                    : new HashSet<string>(StringComparer.Ordinal);
            }
        }

        var visible = entries.Values
            .Where(static entry => !entry.IsHidden)
            .OrderBy(static entry => entry.Order)
            .Select(entry =>
            {
                var previousProvider = previous?.GetProvider(entry.Template.Id);
                var snapshot = ModelCatalogSnapshot<PresetModelDefinition, string>.Create(
                    entry.Definitions.Select(static definition => KeyValuePair.Create(definition.ModelId, definition)),
                    previousProvider?.DefinitionSnapshot);
                return new PresetModelProviderCatalog(entry.Template, snapshot, entry.SourceStatus, entry.SourceModelIds);
            })
            .ToArray();

        return new PresetModelCatalog(visible, isAnySourceValidated);
    }

    private static ModelProviderTemplate? TryCreateProviderTemplate(CloudPresetProviderPatch patch)
    {
        if (patch.DisplayNameKey is null ||
            string.IsNullOrWhiteSpace(patch.Endpoint) ||
            patch.Schema is not { } schema)
        {
            return null;
        }

        return new ModelProviderTemplate
        {
            Id = patch.Id,
            DisplayNameKey = patch.DisplayNameKey,
            GroupId = patch.GroupId,
            GroupDisplayNameKey = patch.GroupDisplayNameKey,
            VariantDisplayNameKey = patch.VariantDisplayNameKey,
            BadgeKey = patch.BadgeKey,
            CatalogSource = patch.CatalogSource ?? PresetModelCatalogSource.Cloud,
            SearchKeywords = patch.SearchKeywords,
            LightIconUrl = patch.LightIconUrl,
            DarkIconUrl = patch.DarkIconUrl,
            Endpoint = patch.Endpoint,
            OfficialWebsiteUrl = patch.OfficialWebsiteUrl,
            ApiKeyUrl = patch.ApiKeyUrl,
            DocumentationUrl = patch.DocumentationUrl,
            Schema = schema,
            OpenAIReasoningToggleFormat = patch.OpenAIReasoningToggleFormat ?? OpenAIReasoningToggleFormat.Auto,
            ModelDefinitions = []
        };
    }

    private static ModelProviderTemplate MergeTemplate(ModelProviderTemplate existing, CloudPresetProviderPatch patch) => existing with
    {
        CatalogSource = patch.CatalogSource ?? existing.CatalogSource,
        DisplayNameKey = patch.DisplayNameKey ?? existing.DisplayNameKey,
        GroupId = patch.GroupId ?? existing.GroupId,
        GroupDisplayNameKey = patch.GroupDisplayNameKey ?? existing.GroupDisplayNameKey,
        VariantDisplayNameKey = patch.VariantDisplayNameKey ?? existing.VariantDisplayNameKey,
        BadgeKey = patch.BadgeKey ?? existing.BadgeKey,
        SearchKeywords = patch.SearchKeywords ?? existing.SearchKeywords,
        LightIconUrl = patch.LightIconUrl ?? existing.LightIconUrl,
        DarkIconUrl = patch.DarkIconUrl ?? existing.DarkIconUrl,
        Endpoint = !string.IsNullOrWhiteSpace(patch.Endpoint) ? patch.Endpoint : existing.Endpoint,
        OfficialWebsiteUrl = patch.OfficialWebsiteUrl ?? existing.OfficialWebsiteUrl,
        ApiKeyUrl = patch.ApiKeyUrl ?? existing.ApiKeyUrl,
        DocumentationUrl = patch.DocumentationUrl ?? existing.DocumentationUrl,
        Schema = patch.Schema ?? existing.Schema,
        OpenAIReasoningToggleFormat = patch.OpenAIReasoningToggleFormat ?? existing.OpenAIReasoningToggleFormat
    };

    private static IReadOnlyList<PresetModelDefinition> BuildCloudDefinitions(
        ModelProviderTemplate provider,
        CloudPresetProviderPatch patch,
        IReadOnlyList<ModelDefinitionTemplate>? existingPolicyModels)
    {
        if (patch.Models is not { Count: > 0 } cloudModels)
        {
            return [];
        }

        var definitions = new List<PresetModelDefinition>(cloudModels.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in cloudModels)
        {
            if (string.IsNullOrWhiteSpace(entry.Model.ModelId) || !seen.Add(entry.Model.ModelId))
            {
                continue;
            }

            var policy = existingPolicyModels?.FirstOrDefault(model => model.ModelId == entry.Model.ModelId);
            var model = entry.Model with
            {
                DeprecationDate = entry.Model.DeprecationDate ?? policy?.DeprecationDate,
                Specializations = entry.Model.Specializations != ModelSpecializations.Default
                    ? entry.Model.Specializations
                    : policy?.Specializations ?? ModelSpecializations.Default,
                IconUrl = entry.Model.IconUrl ?? policy?.IconUrl
            };

            PresetModelOverride? fallbackOverride = null;
            provider.ModelOverrides?.TryGetValue(model.ModelId, out fallbackOverride);
            var effectiveSchema = entry.Schema ?? fallbackOverride?.Schema ?? provider.Schema;
            var effectiveEndpoint = !string.IsNullOrWhiteSpace(entry.Endpoint)
                ? entry.Endpoint
                : fallbackOverride?.Endpoint ?? provider.Endpoint;
            var effectiveToggle = entry.OpenAIReasoningToggleFormat
                ?? fallbackOverride?.OpenAIReasoningToggleFormat
                ?? provider.OpenAIReasoningToggleFormat;

            definitions.Add(new PresetModelDefinition(model, effectiveSchema, effectiveEndpoint, effectiveToggle));
        }

        definitions.Sort(static (left, right) => ModelDefinitionComparer.Shared.Compare(left.Model, right.Model));
        if (definitions.Count > 0 && !definitions.Any(static definition => definition.Model.IsDefault))
        {
            definitions[0] = definitions[0] with { Model = definitions[0].Model with { IsDefault = true } };
        }

        return definitions;
    }

    private static PresetModelDefinition[] ReapplyProviderDefaults(
        IReadOnlyList<PresetModelDefinition> definitions,
        ModelProviderTemplate provider) =>
    [
        .. definitions.Select(definition =>
        {
            PresetModelOverride? modelOverride = null;
            provider.ModelOverrides?.TryGetValue(definition.ModelId, out modelOverride);
            return definition with
            {
                Schema = modelOverride?.Schema ?? definition.Schema,
                Endpoint = modelOverride?.Endpoint ?? provider.Endpoint,
                OpenAIReasoningToggleFormat = modelOverride?.OpenAIReasoningToggleFormat ?? definition.OpenAIReasoningToggleFormat
            };
        })
    ];

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0) return;

        foreach (var source in _sources)
        {
            source.CatalogChanged -= HandleSourceCatalogChanged;
            source.PropertyChanged -= HandleSourcePropertyChanged;
        }
    }

    private sealed class MutableProviderEntry(
        ModelProviderTemplate template,
        int order,
        bool isHidden,
        IReadOnlyList<PresetModelDefinition> definitions,
        PresetModelSourceStatus sourceStatus,
        IReadOnlySet<string> sourceModelIds,
        ModelProviderTemplate? baseTemplate)
    {
        public ModelProviderTemplate Template { get; set; } = template;
        public int Order { get; set; } = order;
        public bool IsHidden { get; set; } = isHidden;
        public IReadOnlyList<PresetModelDefinition> Definitions { get; set; } = definitions;
        public PresetModelSourceStatus SourceStatus { get; set; } = sourceStatus;
        public IReadOnlySet<string> SourceModelIds { get; set; } = sourceModelIds;
        public ModelProviderTemplate? BaseTemplate { get; } = baseTemplate;
    }
}
