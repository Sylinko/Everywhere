using Everywhere.Common;
using Microsoft.Extensions.Logging;

namespace Everywhere.AI;

/// <summary>
/// Publishes the models.dev catalog for locally supported <see cref="PresetModelCatalogSource.ModelsDev"/>
/// providers. Cached definitions remain usable while the source is being revalidated; authority is
/// granted only by the current application session. Providers managed by <see cref="PresetModelCatalogSource.Cloud"/>
/// are preserved untouched so missing models.dev entries never clear them.
/// </summary>
public sealed partial class ModelsDevPresetModelProvider(
    IHttpClientFactory httpClientFactory,
    ILogger<ModelsDevPresetModelProvider> logger
) : ModelCatalogProvider<Dictionary<string, ModelsDevProvider>, ModelsDevPresetModelProvider.PreparedCatalog>(
        new ModelsDevModelCatalogClient(httpClientFactory, MaximumCatalogBytes),
        new ModelsDevCatalogCacheStore(Path.Combine(RuntimeConstants.CacheFolderPath, "models-dev.json"), MaximumCatalogBytes),
        logger),
    IPresetModelProvider,
    IPresetModelCatalogSource,
    IAsyncInitializer
{
    public PresetModelCatalog Catalog => Volatile.Read(ref _catalog);

    public PresetModelCatalogContribution Contribution => Volatile.Read(ref _contribution);

    public event EventHandler? CatalogChanged;

    protected override int CacheVersion => 1;

    private const long MaximumCatalogBytes = 32 * 1024 * 1024;

    private PresetModelCatalog _catalog = CreateInitialCatalog();
    private PresetModelCatalogContribution _contribution = PresetModelCatalogContribution.Empty;

    #region IAsyncInitializer

    /// <inheritdoc />
    static AsyncInitializerIndex IAsyncInitializer.Index => AsyncInitializerIndex.Network + 1;

    /// <inheritdoc />
    Task IAsyncInitializer.InitializeAsync(CancellationToken cancellationToken) => InitializeSourceAsync(cancellationToken);

    /// <inheritdoc />
    Task IPresetModelCatalogSource.InitializeAsync(CancellationToken cancellationToken) => InitializeSourceAsync(cancellationToken);

    private Task InitializeSourceAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        BindApplicationLifetime(cancellationToken);
        RefreshInBackground();
        return Task.CompletedTask;
    }

    #endregion

    protected override PreparedCatalog PrepareCatalog(Dictionary<string, ModelsDevProvider> providers) => ConvertCatalog(providers);

    protected override void ApplyCatalog(PreparedCatalog prepared, bool isAuthoritative)
    {
        if (IsDisposed) return;

        var previous = Catalog;
        var providers = new List<PresetModelProviderCatalog>();
        var replacements = new Dictionary<string, PresetModelProviderCatalog>(StringComparer.Ordinal);
        foreach (var template in PresetModelTemplates.Providers)
        {
            var current = previous.GetProvider(template.Id);
            if (template.CatalogSource != PresetModelCatalogSource.ModelsDev)
            {
                var fallback = current ?? CreateInitialProviderCatalog(template);
                providers.Add(fallback);
                continue;
            }

            var source = prepared.Providers[template.Id];
            var definitions = source.SourceStatus switch
            {
                PresetModelSourceStatus.Available => source.Models,
                PresetModelSourceStatus.Missing => [],
                _ => current?.Definitions ?? SortDefinitions(template)
            };
            var snapshot = ModelCatalogSnapshot<PresetModelDefinition, string>.Create(
                definitions.Select(static model => KeyValuePair.Create(model.ModelId, model)),
                current?.DefinitionSnapshot);
            var providerCatalog = new PresetModelProviderCatalog(
                template,
                snapshot,
                isAuthoritative ? source.SourceStatus : PresetModelSourceStatus.Unknown,
                isAuthoritative ? source.SourceModelIds : new HashSet<string>(StringComparer.Ordinal));
            providers.Add(providerCatalog);
            replacements[template.Id] = providerCatalog;
        }

        Volatile.Write(ref _catalog, new PresetModelCatalog(providers, isAuthoritative));
        Volatile.Write(ref _contribution, new PresetModelCatalogContribution(isAuthoritative, ProviderReplacements: replacements));
    }

    protected override void ClearPublishedCatalog()
    {
        if (IsDisposed) return;

        Volatile.Write(ref _catalog, CreateInitialCatalog());
        Volatile.Write(ref _contribution, PresetModelCatalogContribution.Empty);
    }

    protected override void OnCatalogChanged()
    {
        if (IsDisposed) return;

        OnPropertyChanged(nameof(Catalog));
        RaiseCatalogChanged(CatalogChanged);
    }

    internal static PresetModelProviderCatalog CreateInitialProviderCatalog(ModelProviderTemplate template) =>
        new(
            template,
            ModelCatalogSnapshot<PresetModelDefinition, string>.Create(
                SortDefinitions(template)
                    .Select(static model => KeyValuePair.Create(model.ModelId, model))),
            PresetModelSourceStatus.Unknown,
            new HashSet<string>(StringComparer.Ordinal));

    private static PresetModelCatalog CreateInitialCatalog() =>
        new(PresetModelTemplates.Providers.Select(CreateInitialProviderCatalog), false);

    private static PresetModelDefinition[] SortDefinitions(ModelProviderTemplate template) =>
        [.. template.ModelDefinitions
            .OrderBy(static model => model, ModelDefinitionComparer.Shared)
            .Select(model => PresetModelCatalogMapping.CreateDefinition(template, model))];

    public sealed record PreparedCatalog(IReadOnlyDictionary<string, PreparedProvider> Providers);

    public sealed record PreparedProvider(
        PresetModelSourceStatus SourceStatus,
        IReadOnlyList<PresetModelDefinition> Models,
        IReadOnlySet<string> SourceModelIds
    );
}
