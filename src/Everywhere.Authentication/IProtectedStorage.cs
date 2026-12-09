namespace Everywhere.Authentication;

/// <summary>
/// Missing data returns null; denial, corruption and I/O failure throw;
/// callers hold the exclusive lease through read/modify/write.
/// </summary>
public interface IProtectedStorage
{
    /// <summary>
    /// Acquires exclusive ownership of a slot until the returned lease is disposed.
    /// Hold it across the entire read, remote rotation, and write or delete transaction.
    /// </summary>
    Task<IAsyncDisposable> AcquireAsync(string key, CancellationToken cancellationToken);

    /// <summary>
    /// Reads a protected value under the caller's lease; only confirmed absence returns null.
    /// </summary>
    Task<string?> ReadAsync(string key, CancellationToken cancellationToken);

    /// <summary>
    /// Replaces the protected value under the caller's lease, throwing if storage cannot confirm the write.
    /// </summary>
    Task WriteAsync(string key, string value, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes the value under the caller's lease. Confirmed absence is success; access failures throw.
    /// </summary>
    Task DeleteAsync(string key, CancellationToken cancellationToken);
}

/// <summary>
/// Persists one credential set while allowing providers to retain their own storage format.
/// Cloud preserves its deployed wire format; all operations share the protected-storage lease contract.
/// </summary>
public interface ICredentialPersistence
{
    /// <summary>
    /// Acquires exclusive ownership across the complete credential transaction until disposal.
    /// </summary>
    Task<IAsyncDisposable> AcquireAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Reads credentials under the caller's lease; absence returns null and invalid or inaccessible data throws.
    /// </summary>
    Task<TokenCredentials?> ReadAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Persists the complete credential set, including its revision and renewal marker, under the caller's lease.
    /// </summary>
    Task WriteAsync(TokenCredentials credentials, CancellationToken cancellationToken);

    /// <summary>
    /// Removes the credential set under the caller's lease, succeeding if already absent.
    /// </summary>
    Task DeleteAsync(CancellationToken cancellationToken);
}
