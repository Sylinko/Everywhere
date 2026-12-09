using System.Text.Json.Serialization;

namespace Everywhere.Authentication;

/// <summary>
/// Infrastructure-only secret transaction. Metadata is provider-owned protected JSON.
/// </summary>
public sealed class TokenCredentials
{
    /// <summary>
    /// Gets the protected credential record's serialization version.
    /// </summary>
    public int SchemaVersion { get; init; } = 1;

    /// <summary>
    /// Gets the token-set revision, changed by rotation independently of the session lifetime.
    /// </summary>
    public Guid Revision { get; init; } = Guid.NewGuid();

    /// <summary>
    /// Gets the secret bearer credential used for provider resource access.
    /// </summary>
    public required string AccessToken { get; init; }

    /// <summary>
    /// Gets the secret renewal credential, or an empty value when renewal is unavailable.
    /// </summary>
    public required string RefreshToken { get; init; }

    /// <summary>
    /// Gets the provider identity token, also used to authenticate Cloud API requests.
    /// </summary>
    public string? IdToken { get; init; }

    /// <summary>
    /// Gets the absolute expiry used for local freshness checks.
    /// </summary>
    public required DateTimeOffset ExpiresAt { get; init; }

    /// <summary>
    /// Gets protected provider JSON, which can contain nonce history and must not enter public snapshots.
    /// </summary>
    public string? Metadata { get; init; }

    /// <summary>
    /// Gets whether rotation was journaled without a confirmed outcome; restoration must not reuse this token.
    /// </summary>
    public bool RenewalPending { get; init; }

    /// <summary>
    /// Checks whether expiry lies strictly beyond the current UTC time plus the requested margin.
    /// </summary>
    public bool IsFresh(TimeSpan margin) => ExpiresAt > DateTimeOffset.UtcNow + margin;

    /// <summary>
    /// Copies this token set with a changed renewal marker while retaining its revision and secrets.
    /// </summary>
    public TokenCredentials WithRenewalPending(bool value) => new()
    {
        Revision = Revision,
        AccessToken = AccessToken,
        RefreshToken = RefreshToken,
        IdToken = IdToken,
        ExpiresAt = ExpiresAt,
        Metadata = Metadata,
        RenewalPending = value
    };
}

/// <summary>
/// Provides generated serialization metadata for protected credential records.
/// </summary>
[JsonSerializable(typeof(TokenCredentials))]
public partial class CredentialJsonContext : JsonSerializerContext;
