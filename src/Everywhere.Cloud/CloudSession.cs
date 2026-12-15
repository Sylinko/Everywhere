using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Everywhere.Authentication;

namespace Everywhere.Cloud;

/// <summary>
/// Owns the Cloud credential protocol and its deployed vault format. Factory-created transports
/// are scoped to each operation; the outer client owns UI, browser callbacks, and account data.
/// </summary>
internal sealed partial class CloudSession(IProtectedStorage storage, IHttpClientFactory httpClientFactory)
    : AuthenticationSession(new CloudCredentialPersistence(storage), TimeSpan.FromSeconds(60))
{
    private const string TokenEndpoint = $"{CloudConstants.AccountBaseUrl}/api/auth/oauth2/token";
    private const string RevokeEndpoint = $"{CloudConstants.AccountBaseUrl}/api/auth/oauth2/revoke";

    /// <inheritdoc />
    protected override bool UsesRotatingRefreshTokens => false;

    internal Task<TokenCredentials> ExchangeCodeAsync(string code, AuthorizationAttempt attempt, CancellationToken cancellationToken) =>
        RequestTokenAsync(
            new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = attempt.RedirectUri.OriginalString,
                ["client_id"] = CloudConstants.ClientId,
                ["code_verifier"] = attempt.Verifier
            },
            cancellationToken);

    /// <inheritdoc />
    protected override Task<TokenCredentials> RefreshCoreAsync(TokenCredentials credentials, CancellationToken cancellationToken) =>
        RequestTokenAsync(
            new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = credentials.RefreshToken,
                ["client_id"] = CloudConstants.ClientId
            },
            cancellationToken);

    /// <inheritdoc />
    protected override AuthenticationFailure ClassifyTokenError(HttpStatusCode status, string? code, string? requestId)
    {
        var recovery = code switch
        {
            "invalid_grant" or "invalid_token" => AuthenticationRecovery.SignIn,
            "invalid_client" => AuthenticationRecovery.Configuration,
            _ => AuthenticationRecovery.RetryLater
        };
        return new AuthenticationFailure(recovery, code ?? $"http_{(int)status}", status, requestId);
    }

    private async Task<TokenCredentials> RequestTokenAsync(Dictionary<string, string> parameters, CancellationToken cancellationToken)
    {
        using var client = httpClientFactory.CreateClient(OAuthCloudClient.TransportName);
        var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(parameters)
        };
        var (token, _) = await SendTokenRequestAsync(client, request, TokenDataJsonContext.Default.TokenData, cancellationToken)
            .ConfigureAwait(false);
        if (string.IsNullOrEmpty(token.AccessToken) || string.IsNullOrEmpty(token.RefreshToken))
        {
            throw MalformedGrant();
        }

        try
        {
            return token.Normalize();
        }
        catch (ArgumentOutOfRangeException)
        {
            throw MalformedGrant();
        }
    }

    /// <inheritdoc />
    protected override async Task<bool> RevokeCoreAsync(TokenCredentials credentials, CancellationToken cancellationToken)
    {
        using var client = httpClientFactory.CreateClient(OAuthCloudClient.TransportName);
        var isConfirmed = true;
        foreach (var entry in new[] { (credentials.AccessToken, "access_token"), (credentials.RefreshToken, "refresh_token") })
        {
            if (string.IsNullOrEmpty(entry.Item1)) continue;

            using var request = new HttpRequestMessage(HttpMethod.Post, RevokeEndpoint);
            request.Content = new FormUrlEncodedContent(
                new Dictionary<string, string>
                {
                    ["token"] = entry.Item1,
                    ["token_type_hint"] = entry.Item2,
                    ["client_id"] = CloudConstants.ClientId
                });
            var response = await SendAsync(client, request, cancellationToken).ConfigureAwait(false);
            isConfirmed &= (int)response.Status is >= 200 and <= 299;
        }

        return isConfirmed;
    }

    private static AuthenticationException MalformedGrant() =>
        new(
            new AuthenticationFailure(
                AuthenticationRecovery.RetryLater,
                "malformed_token_response",
                ExchangeOutcome: TokenExchangeOutcome.Unknown));

    /// <summary>
    /// Deployed Cloud payload, including absolute Unix expiry. Additional fields journal renewal
    /// without changing legacy field names or interpreting them as OpenAI <c>expires_in</c>.
    /// </summary>
    internal sealed class TokenData
    {
        [JsonPropertyName("refresh_token")]
        public string RefreshToken { get; init; } = string.Empty;

        [JsonPropertyName("access_token")]
        public string? AccessToken { get; init; }

        [JsonPropertyName("id_token")]
        public string? IdToken { get; init; }

        [JsonPropertyName("expires_at")]
        public long ExpiresAtTimestamp { get; init; }

        [JsonPropertyName("revision")]
        public Guid Revision { get; init; }

        [JsonPropertyName("renewal_pending")]
        public bool RenewalPending { get; init; }

        public TokenCredentials Normalize() => new()
        {
            AccessToken = AccessToken ?? string.Empty,
            RefreshToken = RefreshToken,
            IdToken = IdToken,
            ExpiresAt = DateTimeOffset.FromUnixTimeSeconds(ExpiresAtTimestamp),
            RenewalPending = RenewalPending,
            Revision = Revision == Guid.Empty ? LegacyRevision() : Revision
        };

        // Legacy records need a deterministic revision so separate processes agree on the same token set.
        private Guid LegacyRevision() =>
            new(SHA256.HashData(Encoding.UTF8.GetBytes(RefreshToken + "\n" + AccessToken + "\n" + IdToken + "\n" + ExpiresAtTimestamp)).AsSpan(0, 16));

        public override string ToString() => "[protected Cloud credentials]";
    }

    [JsonSerializable(typeof(TokenData))]
    internal partial class TokenDataJsonContext : JsonSerializerContext;

    private sealed class CloudCredentialPersistence(IProtectedStorage storage) : ICredentialPersistence
    {
        private const string Key = "oauth_token_data";

        public Task<IAsyncDisposable> AcquireAsync(CancellationToken cancellationToken) =>
            storage.AcquireAsync(Key, cancellationToken);

        public async Task<TokenCredentials?> ReadAsync(CancellationToken cancellationToken)
        {
            var json = await storage.ReadAsync(Key, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrEmpty(json)) return null;

            var token = JsonSerializer.Deserialize(json, TokenDataJsonContext.Default.TokenData)
                ?? throw new InvalidDataException("Invalid Cloud credential record.");
            return token.Normalize();
        }

        public Task WriteAsync(TokenCredentials credentials, CancellationToken cancellationToken) =>
            storage.WriteAsync(
                Key,
                JsonSerializer.Serialize(
                    new TokenData
                    {
                        AccessToken = credentials.AccessToken,
                        RefreshToken = credentials.RefreshToken,
                        IdToken = credentials.IdToken,
                        ExpiresAtTimestamp = credentials.ExpiresAt.ToUnixTimeSeconds(),
                        Revision = credentials.Revision,
                        RenewalPending = credentials.RenewalPending
                    },
                    TokenDataJsonContext.Default.TokenData),
                cancellationToken);

        public Task DeleteAsync(CancellationToken cancellationToken) =>
            storage.DeleteAsync(Key, cancellationToken);
    }
}
