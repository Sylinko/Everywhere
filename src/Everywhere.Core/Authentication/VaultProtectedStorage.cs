using Everywhere.Interop;

namespace Everywhere.Authentication;

/// <summary>
/// Preserves the deployed OS vault service and key format for host credentials.
/// The session coordinator holds the file lease across vault replacement and renewal.
/// </summary>
/// <param name="service">The operating-system vault service namespace.</param>
/// <param name="leaseDirectory">The private directory used for cooperative cross-process slot locks.</param>
public sealed class VaultProtectedStorage(string service, string leaseDirectory) : IProtectedStorage
{
    /// <inheritdoc />
    public Task<IAsyncDisposable> AcquireAsync(string key, CancellationToken cancellationToken) =>
        StorageFiles.AcquireAsync(leaseDirectory, service + ":" + key, cancellationToken);

    /// <inheritdoc />
    public Task<string?> ReadAsync(string key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.Run(() => NativeSecretStore.Instance.GetSecret(service, key), cancellationToken);
    }

    /// <inheritdoc />
    public Task WriteAsync(string key, string value, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.Run(() => NativeSecretStore.Instance.SetSecret(service, key, value), cancellationToken);
    }

    /// <inheritdoc />
    public Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.Run(() => NativeSecretStore.Instance.DeleteSecret(service, key), cancellationToken);
    }
}
