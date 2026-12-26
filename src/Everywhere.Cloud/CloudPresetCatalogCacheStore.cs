using Everywhere.AI;
using Everywhere.Utilities;

namespace Everywhere.Cloud;

internal sealed class CloudPresetCatalogCacheStore(
    string path,
    long maximumCacheBytes
) : IModelCatalogCacheStore<CloudPresetCatalogSnapshot>
{
    public async ValueTask<ModelCatalogCacheEntry<CloudPresetCatalogSnapshot>?> LoadAsync(CancellationToken cancellationToken)
    {
        var envelope = await AtomicJsonFile
            .ReadAsync(path, CloudPresetCatalogJsonContext.Default.CloudPresetCatalogCacheEnvelope, maximumCacheBytes, cancellationToken)
            .ConfigureAwait(false);
        return envelope is null
            ? null
            : new ModelCatalogCacheEntry<CloudPresetCatalogSnapshot>(
                envelope.Version,
                envelope.ETag,
                envelope.Catalog);
    }

    public ValueTask SaveAsync(ModelCatalogCacheEntry<CloudPresetCatalogSnapshot> entry, CancellationToken cancellationToken)
    {
        var envelope = new CloudPresetCatalogCacheEnvelope(entry.Version, entry.EntityTag, entry.Catalog);
        return AtomicJsonFile.WriteAsync(
            path,
            envelope,
            CloudPresetCatalogJsonContext.Default.CloudPresetCatalogCacheEnvelope,
            cancellationToken);
    }

    public ValueTask ClearAsync(CancellationToken cancellationToken)
    {
        AtomicJsonFile.DeleteIfExists(path);
        AtomicJsonFile.DeleteIfExists(path + ".tmp");
        return ValueTask.CompletedTask;
    }
}
