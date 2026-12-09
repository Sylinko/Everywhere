using System.Net;
using System.Net.Http.Headers;

namespace Everywhere.Authentication;

/// <summary>
/// Shared <see cref="DelegatingHandler"/> providing proactive credential leasing and bounded single-retry
/// recovery when an upstream resource rejects an access or identity credential.
/// </summary>
public class AuthenticationHttpHandler : DelegatingHandler
{
    private const int DefaultMaxBufferedBodyBytes = 16 * 1024 * 1024;

    private readonly AuthenticationSession _session;
    private readonly long? _expectedLifetime;
    private readonly bool _allowBodyReplay;
    private readonly int _maxBufferedBodyBytes;

    /// <summary>
    /// Creates an authentication handler bound to an <see cref="AuthenticationSession"/>.
    /// </summary>
    /// <param name="session">The session supplying credential leases and single-flight renewal.</param>
    /// <param name="expectedLifetime">
    /// Optional fixed sign-in lifetime to bind requests to; <see langword="null"/> captures the current lifetime per request.
    /// </param>
    /// <param name="allowBodyReplay">
    /// Whether requests with bodies (e.g., stateless idempotent inference POSTs) may be buffered up to
    /// <paramref name="maxBufferedBodyBytes"/> for at most one authentication resend.
    /// Body-free <c>GET</c>/<c>HEAD</c> requests are always replayable.
    /// </param>
    /// <param name="maxBufferedBodyBytes">Maximum buffered body size permitted for replay.</param>
    public AuthenticationHttpHandler(
        AuthenticationSession session,
        long? expectedLifetime = null,
        bool allowBodyReplay = false,
        int maxBufferedBodyBytes = DefaultMaxBufferedBodyBytes
    )
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBufferedBodyBytes);

        _session = session;
        _expectedLifetime = expectedLifetime;
        _allowBodyReplay = allowBodyReplay;
        _maxBufferedBodyBytes = maxBufferedBodyBytes;
    }

    /// <inheritdoc />
    protected sealed override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ValidateDestination(request.RequestUri);

        var lifetime = _expectedLifetime ?? _session.Snapshot.Lifetime;
        var lease = await _session.AcquireLeaseAsync(lifetime, cancellationToken).ConfigureAwait(false)
            ?? throw CreateMissingSessionException();

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.CancellationToken);
        var replaySnapshot = await TryCaptureReplaySnapshotAsync(request, linked.Token).ConfigureAwait(false);
        ApplyCredentials(request, lease);
        lease.Validate();

        var response = await base.SendAsync(request, linked.Token).ConfigureAwait(false);
        if (replaySnapshot is null || !ShouldRecoverAuthentication(response))
        {
            return response;
        }

        CredentialLease? renewedLease;
        try
        {
            if (await _session.RefreshAsync(lease.Revision, cancellationToken).ConfigureAwait(false) is null)
            {
                return response;
            }

            renewedLease = await _session.AcquireLeaseAsync(lifetime, cancellationToken).ConfigureAwait(false);
        }
        catch (AuthenticationException ex)
        {
            if (ShouldRethrowRefreshFailure(ex))
            {
                response.Dispose();
                throw;
            }

            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }

        if (renewedLease is null)
        {
            return response;
        }

        renewedLease.Validate();
        response.Dispose();

        using var retryRequest = replaySnapshot.BuildRequest();
        ApplyCredentials(retryRequest, renewedLease);
        return await base.SendAsync(retryRequest, linked.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// Validates the destination URI before attaching credentials.
    /// </summary>
    protected virtual void ValidateDestination(Uri? uri) { }

    /// <summary>
    /// Applies credentials from <paramref name="lease"/> to the outgoing request.
    /// </summary>
    protected virtual void ApplyCredentials(HttpRequestMessage request, CredentialLease lease)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", lease.AccessToken);
    }

    /// <summary>
    /// Creates the exception thrown when no active session lease is available.
    /// </summary>
    protected virtual Exception CreateMissingSessionException() =>
        new AuthenticationException(new AuthenticationFailure(AuthenticationRecovery.SignIn, "session_missing"));

    /// <summary>
    /// Determines whether an HTTP response indicates a rejected credential eligible for one refresh-and-resend attempt.
    /// </summary>
    protected virtual bool ShouldRecoverAuthentication(HttpResponseMessage response) =>
        response.StatusCode == HttpStatusCode.Unauthorized;

    /// <summary>
    /// Determines whether an <see cref="AuthenticationException"/> thrown while refreshing after rejection should
    /// propagate directly instead of returning the original HTTP rejection response.
    /// </summary>
    protected virtual bool ShouldRethrowRefreshFailure(AuthenticationException exception) => false;

    /// <summary>
    /// Determines whether <paramref name="request"/> is eligible for a single authentication resend.
    /// </summary>
    protected virtual bool CanReplayRequest(HttpRequestMessage request)
    {
        if (request.Content is null)
        {
            return request.Method == HttpMethod.Get || request.Method == HttpMethod.Head;
        }

        return _allowBodyReplay;
    }

    private async Task<ReplaySnapshot?> TryCaptureReplaySnapshotAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (!CanReplayRequest(request))
        {
            return null;
        }

        byte[]? bufferedBody = null;
        KeyValuePair<string, IEnumerable<string>>[]? contentHeaders = null;

        if (request.Content is { } content)
        {
            if (content.Headers.ContentLength > _maxBufferedBodyBytes)
            {
                return null;
            }

            bufferedBody = await ReadBoundedContentAsync(content, _maxBufferedBodyBytes, cancellationToken).ConfigureAwait(false);
            if (bufferedBody is null)
            {
                return null;
            }

            contentHeaders = content.Headers
                .Select(static header => new KeyValuePair<string, IEnumerable<string>>(header.Key, header.Value.ToArray()))
                .ToArray();

            var replacement = new ByteArrayContent(bufferedBody);
            foreach (var header in contentHeaders)
            {
                replacement.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            request.Content = replacement;
            content.Dispose();
        }

        return new ReplaySnapshot(request, bufferedBody, contentHeaders);
    }

    private static async Task<byte[]?> ReadBoundedContentAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken cancellationToken
    )
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var destination = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return destination.ToArray();
            }

            if (destination.Length + read > maxBytes)
            {
                if (stream.CanSeek)
                {
                    stream.Position = 0;
                    return null;
                }

                // Non-seekable stream already partially consumed past limit: cannot replay safely, fail explicitly.
                throw new AuthenticationException(
                    new AuthenticationFailure(AuthenticationRecovery.Configuration, "request_body_too_large"));
            }

            destination.Write(buffer, 0, read);
        }
    }

    private sealed class ReplaySnapshot
    {
        private readonly HttpMethod _method;
        private readonly Uri? _requestUri;
        private readonly Version _version;
        private readonly HttpVersionPolicy _versionPolicy;
        private readonly KeyValuePair<string, IEnumerable<string>>[] _headers;
        private readonly KeyValuePair<string, object?>[] _options;
        private readonly byte[]? _body;
        private readonly KeyValuePair<string, IEnumerable<string>>[]? _contentHeaders;

        public ReplaySnapshot(
            HttpRequestMessage request,
            byte[]? body,
            KeyValuePair<string, IEnumerable<string>>[]? contentHeaders
        )
        {
            _method = request.Method;
            _requestUri = request.RequestUri;
            _version = request.Version;
            _versionPolicy = request.VersionPolicy;
            _headers = request.Headers
                .Select(static header => new KeyValuePair<string, IEnumerable<string>>(header.Key, header.Value.ToArray()))
                .ToArray();
            _options = request.Options
                .Select(static option => new KeyValuePair<string, object?>(option.Key, option.Value))
                .ToArray();
            _body = body;
            _contentHeaders = contentHeaders;
        }

        public HttpRequestMessage BuildRequest()
        {
            var clone = new HttpRequestMessage(_method, _requestUri)
            {
                Version = _version,
                VersionPolicy = _versionPolicy
            };

            foreach (var header in _headers)
            {
                clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            foreach (var option in _options)
            {
                clone.Options.Set(new HttpRequestOptionsKey<object?>(option.Key), option.Value);
            }

            if (_body is not null)
            {
                var content = new ByteArrayContent(_body);
                if (_contentHeaders is not null)
                {
                    foreach (var header in _contentHeaders)
                    {
                        content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                    }
                }

                clone.Content = content;
            }

            return clone;
        }
    }
}
