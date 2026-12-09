using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Everywhere.Authentication;

public abstract partial class AuthenticationSession
{
    /// <summary>
    /// Determines which success statuses the provider accepts for a token response.
    /// </summary>
    protected virtual bool IsSuccessfulTokenResponse(HttpStatusCode status) => (int)status is >= 200 and <= 299;

    /// <summary>
    /// Maps an OAuth error code to recovery advice. The common sender supplies exchange certainty
    /// separately, so this classification cannot authorize reuse of a refresh token.
    /// </summary>
    protected abstract AuthenticationFailure ClassifyTokenError(HttpStatusCode status, string? code, string? requestId);

    /// <summary>
    /// Sends one token request and deserializes its provider DTO without retrying. Owns the request,
    /// but not the transport. The returned receipt time anchors relative token expiry before body reads.
    /// Provider validation must complete before these untrusted fields become usable credentials.
    /// </summary>
    protected async Task<(TResponse Response, DateTimeOffset ReceivedAt)> SendTokenRequestAsync<TResponse>(
        HttpClient transport,
        HttpRequestMessage request,
        JsonTypeInfo<TResponse> jsonTypeInfo,
        CancellationToken cancellationToken
    ) where TResponse : class
    {
        using (request)
        {
            var isDispatched = false;
            AuthenticationResponse? response = null;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                isDispatched = true;
                response = await SendAsync(transport, request, cancellationToken).ConfigureAwait(false);
                if (!IsSuccessfulTokenResponse(response.Status))
                {
                    string? code = null;
                    try
                    {
                        code = SafeDiagnostics.Identifier(
                            JsonSerializer.Deserialize(response.Body, AuthenticationJsonContext.Default.OAuthErrorResponse)?.Error);
                    }
                    catch (JsonException)
                    {
                    }

                    // An HTTP error alone may come from a gateway after successful rotation.
                    // Recognize token-endpoint rejection only for explicit OAuth client errors.
                    var isRejected = response.Status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized &&
                        code is "invalid_request" or "invalid_client" or "invalid_grant" or "unauthorized_client" or
                            "unsupported_grant_type" or "invalid_scope" or "invalid_token" or "invalid_refresh_token" or
                            "token_expired" or "refresh_token_expired" or "refresh_token_invalidated" or "refresh_token_reused";
                    var failure = ClassifyTokenError(response.Status, code, response.RequestId);
                    throw new AuthenticationException(
                        failure with
                        {
                            ExchangeOutcome = isRejected ? TokenExchangeOutcome.Rejected : TokenExchangeOutcome.Unknown,
                            BodyShape = code is null ? "unrecognized_error" : "oauth_error"
                        });
                }

                var token = JsonSerializer.Deserialize(response.Body, jsonTypeInfo) ?? throw new JsonException();
                return (token, response.ReceivedAt);
            }
            catch (AuthenticationException ex)
            {
                throw new AuthenticationException(
                    ex.Failure with
                    {
                        ExchangeOutcome = ex.Failure.ExchangeOutcome ?? TokenExchangeOutcome.Unknown
                    });
            }
            catch (Exception ex)
            {
                // Never retain raw bodies, serializer paths, request URLs, or unsafe inner exceptions.
                throw new AuthenticationException(
                    new AuthenticationFailure(
                        AuthenticationRecovery.RetryLater,
                        ex is JsonException or InvalidDataException ? "malformed_token_response" : "token_transport_failed",
                        response?.Status,
                        response?.RequestId,
                        ExchangeOutcome: isDispatched ? TokenExchangeOutcome.Unknown : TokenExchangeOutcome.NotDispatched));
            }
        }
    }

    /// <summary>
    /// Sends once and buffers at most 256 KiB, including for chunked responses. Disposes the response;
    /// the caller owns the request and transport. The transport timeout also bounds body consumption.
    /// Revocation callers retain their own success/retry rules.
    /// </summary>
    protected static async Task<AuthenticationResponse> SendAsync(
        HttpClient transport,
        HttpRequestMessage request,
        CancellationToken cancellationToken
    )
    {
        // ResponseHeadersRead ends HttpClient's own timeout at the headers, before our bounded read.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(transport.Timeout);
        using var response = await transport.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        var receivedAt = DateTimeOffset.UtcNow;
        var requestId = response.Headers.TryGetValues("x-request-id", out var values) ? SafeDiagnostics.Identifier(values.FirstOrDefault()) : null;
        var body = await ReadBoundedAsync(response.Content, timeout.Token).ConfigureAwait(false);
        return new AuthenticationResponse(response.StatusCode, body, receivedAt, requestId);
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        const int maximumLength = 262_144;
        if (content.Headers.ContentLength > maximumLength) throw new InvalidDataException();

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var destination = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var length = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (length == 0) return destination.ToArray();
            if (destination.Length + length > maximumLength) throw new InvalidDataException();
            destination.Write(buffer, 0, length);
        }
    }

    /// <summary>
    /// A bounded, untrusted protocol response. The body may contain credentials and must never be logged.
    /// </summary>
    protected sealed class AuthenticationResponse(HttpStatusCode status, byte[] body, DateTimeOffset receivedAt, string? requestId)
    {
        /// <summary>
        /// Gets the received HTTP status.
        /// </summary>
        public HttpStatusCode Status { get; } = status;

        /// <summary>
        /// Gets the untrusted, potentially secret response bytes.
        /// </summary>
        public byte[] Body { get; } = body;

        /// <summary>
        /// Gets the time at which response headers arrived.
        /// </summary>
        public DateTimeOffset ReceivedAt { get; } = receivedAt;

        /// <summary>
        /// Gets the sanitized provider request identifier.
        /// </summary>
        public string? RequestId { get; } = requestId;
    }
}

internal sealed class OAuthErrorResponse
{
    [JsonPropertyName("error")]
    public string? Error { get; init; }
}

[JsonSerializable(typeof(OAuthErrorResponse))]
internal partial class AuthenticationJsonContext : JsonSerializerContext;
