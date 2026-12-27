using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Everywhere.Common;
using Microsoft.Extensions.Logging;

namespace Everywhere.AI;

/// <summary>
/// Aggregates built-in provider seeds with all registered <see cref="IPresetModelCatalogSource"/>
/// implementations (such as <c>models.dev</c> and <c>everywhere-cloud</c>) into one unified preset catalog.
/// Merging keeps connection overrides unmaterialized until the final pass so provider-level defaults
/// apply uniformly to every surviving entry without post-hoc patching.
/// </summary>
public sealed class CompositePresetModelProvider : ObservableObject, IPresetModelProvider, IAsyncInitializer, IDisposable
{
    public PresetModelCatalog Catalog => Volatile.Read(ref _catalog);

    public bool IsRefreshing => Volatile.Read(ref _isRefreshing);

    public event EventHandler? CatalogChanged;

    private readonly IPresetModelCatalogSource[] _sources;
    private readonly ILogger<CompositePresetModelProvider>? _logger;
    private readonly Lock _mergeLock = new();
    private readonly Lock _refreshStateLock = new();
    private PresetModelCatalog _catalog;
    private bool _isRefreshing;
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
        bool isChanged;
        lock (_refreshStateLock)
        {
            var isRefreshing = _sources.Any(static source => source.IsRefreshing);
            isChanged = _isRefreshing != isRefreshing;
            _isRefreshing = isRefreshing;
        }

        if (isChanged)
        {
            OnPropertyChanged(nameof(IsRefreshing));
        }
    }

    private PresetModelCatalog BuildCatalog(PresetModelCatalog? previous)
    {
        var entries = new Dictionary<string, MutableProviderEntry>(StringComparer.Ordinal);
        var defaultOrder = 0;
        foreach (var seed in PresetModelTemplates.Seeds)
        {
            entries[seed.Provider.Id] = new MutableProviderEntry(
                seed.Provider,
                defaultOrder++,
                isHidden: false,
                seed.CreateFallbackEntries(),
                PresetModelSourceStatus.Unknown,
                new HashSet<string>(StringComparer.Ordinal),
                builtInSeed: seed);
        }

        var isAnySourceValidated = false;
        var contributions = _sources.Select(static source => source.Contribution).ToArray();

        // Pass 1: apply models.dev-style provider entry replacements without touching cloud-managed providers.
        foreach (var contribution in contributions)
        {
            if (contribution.IsValidated) isAnySourceValidated = true;
            if (contribution.ProviderReplacements is not { Count: > 0 } replacements) continue;

            foreach (var (providerId, replacement) in replacements)
            {
                if (!entries.TryGetValue(providerId, out var existing)) continue;
                if (existing.Provider.CatalogSource != PresetModelCatalogSource.ModelsDev) continue;

                if (replacement.ShouldReplaceModels)
                {
                    existing.Entries = replacement.Models;
                }

                existing.SourceStatus = replacement.SourceStatus;
                existing.SourceModelIds = replacement.SourceModelIds;
            }
        }

        // Pass 2: apply first-party cloud patches (new relay providers, metadata/connection updates, hidden flags, and model layers).
        // Transport safety (public HTTPS only) is enforced by CloudPresetModelCatalogSource.
        foreach (var contribution in contributions)
        {
            if (contribution.CloudPatches is not { Count: > 0 } patches) continue;

            foreach (var patch in patches)
            {
                if (string.IsNullOrWhiteSpace(patch.Id)) continue;

                if (!entries.TryGetValue(patch.Id, out var existing))
                {
                    if (patch.IsHidden == true) continue;

                    var created = TryCreateProvider(patch);
                    if (created is null) continue;

                    var isAuthoritative = contribution.IsValidated && patch.HasAuthoritativeModels;
                    entries[patch.Id] = new MutableProviderEntry(
                        created,
                        patch.Order ?? defaultOrder++,
                        isHidden: false,
                        BuildCloudEntries(patch, builtInSeed: null),
                        isAuthoritative ? PresetModelSourceStatus.Available : PresetModelSourceStatus.Unknown,
                        isAuthoritative
                            ? patch.SourceModelIds ?? new HashSet<string>(StringComparer.Ordinal)
                            : new HashSet<string>(StringComparer.Ordinal),
                        builtInSeed: null);
                    continue;
                }

                existing.Provider = MergeProvider(existing.Provider, patch);
                if (patch.Order is { } order) existing.Order = order;
                if (patch.IsHidden is { } isHidden) existing.IsHidden = isHidden;

                if (patch.Models is null)
                {
                    continue;
                }

                if (!patch.HasAuthoritativeModels)
                {
                    // Retain fallback/previous entries when every entry in a non-empty cloud model map failed mapping.
                    existing.SourceStatus = contribution.IsValidated ? PresetModelSourceStatus.Unmappable : PresetModelSourceStatus.Unknown;
                    if (contribution.IsValidated && patch.SourceModelIds is { } knownIds)
                    {
                        existing.SourceModelIds = knownIds;
                    }

                    continue;
                }

                existing.Entries = BuildCloudEntries(patch, existing.BuiltInSeed);
                existing.SourceStatus = contribution.IsValidated ? PresetModelSourceStatus.Available : PresetModelSourceStatus.Unknown;
                existing.SourceModelIds = contribution.IsValidated
                    ? patch.SourceModelIds ?? new HashSet<string>(StringComparer.Ordinal)
                    : new HashSet<string>(StringComparer.Ordinal);
            }
        }

        // Pass 3: materialize connection profiles once against each provider's final merged defaults.
        var visible = entries.Values
            .Where(static entry => !entry.IsHidden)
            .OrderBy(static entry => entry.Order)
            .Select(entry =>
            {
                var previousProvider = previous?.GetProvider(entry.Provider.Id);
                var materialized = entry.Entries.Select(modelEntry =>
                    PresetModelCatalogMapping.MaterializeDefinition(entry.Provider, modelEntry));
                var snapshot = ModelCatalogSnapshot<PresetModelDefinition, string>.Create(
                    materialized.Select(static definition => KeyValuePair.Create(definition.ModelId, definition)),
                    previousProvider?.DefinitionSnapshot);
                return new PresetModelProviderCatalog(entry.Provider, snapshot, entry.SourceStatus, entry.SourceModelIds);
            })
            .ToArray();

        return new PresetModelCatalog(visible, isAnySourceValidated);
    }

    private static PresetProvider? TryCreateProvider(CloudPresetProviderPatch patch)
    {
        if (patch.DisplayNameKey is null ||
            string.IsNullOrWhiteSpace(patch.ConnectionOverrides.Endpoint) ||
            patch.ConnectionOverrides.Schema is not { } schema)
        {
            return null;
        }

        return new PresetProvider
        {
            Id = patch.Id,
            DisplayNameKey = patch.DisplayNameKey,
            GroupId = patch.GroupId,
            GroupDisplayNameKey = patch.GroupDisplayNameKey,
            VariantDisplayNameKey = patch.VariantDisplayNameKey,
            BadgeKey = patch.BadgeKey,
            CatalogSource = patch.CatalogSource ?? PresetModelCatalogSource.Cloud,
            SearchKeywords = patch.SearchKeywords ?? default,
            LightIconUrl = patch.LightIconUrl,
            DarkIconUrl = patch.DarkIconUrl,
            DefaultConnection = new ModelConnectionProfile(
                schema,
                patch.ConnectionOverrides.Endpoint,
                patch.ConnectionOverrides.OpenAIReasoningToggleFormat ?? OpenAIReasoningToggleFormat.Auto),
            OfficialWebsiteUrl = patch.OfficialWebsiteUrl,
            ApiKeyUrl = patch.ApiKeyUrl,
            DocumentationUrl = patch.DocumentationUrl
        };
    }

    private static PresetProvider MergeProvider(PresetProvider existing, CloudPresetProviderPatch patch) => existing with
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
        DefaultConnection = patch.ConnectionOverrides.ApplyTo(existing.DefaultConnection),
        OfficialWebsiteUrl = patch.OfficialWebsiteUrl ?? existing.OfficialWebsiteUrl,
        ApiKeyUrl = patch.ApiKeyUrl ?? existing.ApiKeyUrl,
        DocumentationUrl = patch.DocumentationUrl ?? existing.DocumentationUrl
    };

    private static IReadOnlyList<PresetCatalogModelEntry> BuildCloudEntries(
        CloudPresetProviderPatch patch,
        BuiltInPresetProvider? builtInSeed)
    {
        if (patch.Models is not { Count: > 0 } cloudModels)
        {
            return [];
        }

        var entries = new List<PresetCatalogModelEntry>(cloudModels.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in cloudModels)
        {
            if (string.IsNullOrWhiteSpace(entry.Model.ModelId) || !seen.Add(entry.Model.ModelId))
            {
                continue;
            }

            var policy = builtInSeed?.FallbackModels.FirstOrDefault(model => model.ModelId == entry.Model.ModelId);
            var model = entry.Model with
            {
                DeprecationDate = entry.Model.DeprecationDate ?? policy?.DeprecationDate,
                Specializations = entry.ExplicitSpecializations ?? policy?.Specializations ?? ModelSpecializations.Default,
                IconUrl = entry.Model.IconUrl ?? policy?.IconUrl
            };

            var fallbackOverrides = default(ModelConnectionOverrides);
            builtInSeed?.ModelOverrides?.TryGetValue(model.ModelId, out fallbackOverrides);
            var effectiveOverrides = fallbackOverrides.Overlay(entry.ConnectionOverrides);
            entries.Add(new PresetCatalogModelEntry(model, effectiveOverrides, entry.ExplicitSpecializations));
        }

        entries.Sort(static (left, right) => ModelDefinitionComparer.Shared.Compare(left.Model, right.Model));
        if (entries.Count > 0 && !entries.Any(static entry => entry.Model.IsDefault))
        {
            entries[0] = entries[0] with { Model = entries[0].Model with { IsDefault = true } };
        }

        return entries;
    }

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
        PresetProvider provider,
        int order,
        bool isHidden,
        IReadOnlyList<PresetCatalogModelEntry> entries,
        PresetModelSourceStatus sourceStatus,
        IReadOnlySet<string> sourceModelIds,
        BuiltInPresetProvider? builtInSeed)
    {
        public PresetProvider Provider { get; set; } = provider;
        public int Order { get; set; } = order;
        public bool IsHidden { get; set; } = isHidden;
        public IReadOnlyList<PresetCatalogModelEntry> Entries { get; set; } = entries;
        public PresetModelSourceStatus SourceStatus { get; set; } = sourceStatus;
        public IReadOnlySet<string> SourceModelIds { get; set; } = sourceModelIds;
        public BuiltInPresetProvider? BuiltInSeed { get; } = builtInSeed;
    }
}
