using System.Text.Json;

namespace Everywhere.Authentication;

/// <summary>
/// Persists <see cref="TokenCredentials"/> JSON through an <see cref="IProtectedStorage"/> slot.
/// </summary>
/// <param name="storage">The underlying protected storage implementation.</param>
/// <param name="key">The slot key owned by this session.</param>
public sealed class ProtectedCredentialPersistence(IProtectedStorage storage, string key) : ICredentialPersistence
{
    /// <inheritdoc />
    public Task<IAsyncDisposable> AcquireAsync(CancellationToken cancellationToken) =>
        storage.AcquireAsync(key, cancellationToken);

    /// <inheritdoc />
    public async Task<TokenCredentials?> ReadAsync(CancellationToken cancellationToken)
    {
        var json = await storage.ReadAsync(key, cancellationToken).ConfigureAwait(false);
        if (json is null) return null;

        var value = JsonSerializer.Deserialize(json, CredentialJsonContext.Default.TokenCredentials);
        if (value is not { SchemaVersion: 1 } || value.Revision == Guid.Empty || string.IsNullOrEmpty(value.AccessToken))
        {
            throw new AuthenticationException(new AuthenticationFailure(AuthenticationRecovery.Storage, "invalid_credential_record"));
        }

        return value;
    }

    /// <inheritdoc />
    public Task WriteAsync(TokenCredentials credentials, CancellationToken cancellationToken) =>
        storage.WriteAsync(key, JsonSerializer.Serialize(credentials, CredentialJsonContext.Default.TokenCredentials), cancellationToken);

    /// <inheritdoc />
    public Task DeleteAsync(CancellationToken cancellationToken) =>
        storage.DeleteAsync(key, cancellationToken);
}
