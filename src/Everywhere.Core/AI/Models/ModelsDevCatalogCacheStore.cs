using Everywhere.Utilities;

namespace Everywhere.AI;

internal sealed class ModelsDevCatalogCacheStore(
    string path,
    long maximumCacheBytes
) : IModelCatalogCacheStore<Dictionary<string, ModelsDevProvider>>
{
    public async ValueTask<ModelCatalogCacheEntry<Dictionary<string, ModelsDevProvider>>?> LoadAsync(
        CancellationToken cancellationToken
    )
    {
        var envelope = await AtomicJsonFile
            .ReadAsync(path, ModelsDevJsonContext.Default.ModelsDevCacheEnvelope, maximumCacheBytes, cancellationToken)
            .ConfigureAwait(false);
        return envelope is null
            ? null
            : new ModelCatalogCacheEntry<Dictionary<string, ModelsDevProvider>>(
                envelope.Version,
                envelope.ETag,
                envelope.Providers);
    }

    public ValueTask SaveAsync(
        ModelCatalogCacheEntry<Dictionary<string, ModelsDevProvider>> entry,
        CancellationToken cancellationToken
    )
    {
        var envelope = new ModelsDevCacheEnvelope(entry.Version, entry.EntityTag, entry.Catalog);
        return AtomicJsonFile.WriteAsync(
            path,
            envelope,
            ModelsDevJsonContext.Default.ModelsDevCacheEnvelope,
            cancellationToken);
    }

    public ValueTask ClearAsync(CancellationToken cancellationToken)
    {
        AtomicJsonFile.DeleteIfExists(path);
        AtomicJsonFile.DeleteIfExists(path + ".tmp");
        return ValueTask.CompletedTask;
    }
}
