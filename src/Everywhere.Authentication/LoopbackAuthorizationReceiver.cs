using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Everywhere.Authentication;

/// <summary>
/// Loopback TCP-based HTTP receiver for OAuth authorization callbacks.
/// Uses <see cref="TcpListener"/> rather than <c>HttpListener</c> to avoid Windows URL ACL requirements
/// while enforcing strict loopback, method, header-size, and single-consumption invariants.
/// </summary>
public sealed class LoopbackAuthorizationReceiver : IDisposable
{
    private const int MaxRequestLineChars = 16_384;
    private const int MaxHeaderBytes = 32_768;
    private const int MaxTotalHeadBytes = 49_152;
    private const string DefaultSuccessBody = "Authorization received. You may close this window.";
    private const string DefaultErrorBody = "Invalid authorization callback.";

    /// <summary>
    /// Gets the authorization attempt bound to this listener's actual loopback redirect URI.
    /// </summary>
    public AuthorizationAttempt Attempt { get; }

    private readonly TcpListener _listener;
    private readonly int _port;
    private readonly string _successBody;
    private readonly string _errorBody;
    private readonly string _contentType;
    private int _disposed;

    private LoopbackAuthorizationReceiver(
        TcpListener listener,
        int port,
        Uri redirectUri,
        string successBody,
        string errorBody,
        string contentType
    )
    {
        _listener = listener;
        _port = port;
        Attempt = new AuthorizationAttempt(redirectUri);
        _successBody = successBody;
        _errorBody = errorBody;
        _contentType = contentType;
    }

    /// <summary>
    /// Binds a loopback listener before browser launch, trying preferred ports first and then random ephemeral ports.
    /// </summary>
    /// <param name="preferredPorts">Optional preferred ports tried in order before falling back to high ephemeral ports.</param>
    /// <param name="callbackPath">Expected callback path starting with <c>/</c>.</param>
    /// <param name="successResponseBody">Optional response body returned on an accepted callback.</param>
    /// <param name="errorResponseBody">Optional response body returned on a rejected request.</param>
    /// <param name="contentType">Content-Type header value for the HTTP response.</param>
    public static LoopbackAuthorizationReceiver Start(
        IReadOnlyList<int>? preferredPorts = null,
        string callbackPath = "/auth/callback",
        string? successResponseBody = null,
        string? errorResponseBody = null,
        string contentType = "text/plain; charset=utf-8"
    )
    {
        if (string.IsNullOrWhiteSpace(callbackPath) || !callbackPath.StartsWith('/'))
        {
            throw new ArgumentException("Callback path must start with '/'.", nameof(callbackPath));
        }

        var candidates = (preferredPorts ?? [])
            .Concat(Enumerable.Range(0, 15).Select(static _ => RandomNumberGenerator.GetInt32(49152, 65536)))
            .Append(0);

        foreach (var port in candidates)
        {
            var listener = new TcpListener(IPAddress.Loopback, port);
            try
            {
                listener.Start();
                var boundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
                var redirectUri = new Uri($"http://127.0.0.1:{boundPort}{callbackPath}");
                return new LoopbackAuthorizationReceiver(
                    listener,
                    boundPort,
                    redirectUri,
                    successResponseBody ?? DefaultSuccessBody,
                    errorResponseBody ?? DefaultErrorBody,
                    contentType);
            }
            catch (SocketException)
            {
                listener.Stop();
            }
            catch
            {
                listener.Stop();
                throw;
            }
        }

        throw new AuthenticationException(new AuthenticationFailure(AuthenticationRecovery.Configuration, "loopback_bind_failed"));
    }

    /// <summary>
    /// Waits for one valid local callback, returning the decoded query parameters that consumed the attempt.
    /// Cancellation stops the listener; rejected requests do not consume the authorization state.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>> ReceiveAsync(CancellationToken cancellationToken)
    {
        await using var canceled = cancellationToken.Register(StopListener);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
            {
                throw new OperationCanceledException(cancellationToken);
            }
            catch (SocketException)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            using (client)
            {
                if (client.Client.RemoteEndPoint is not IPEndPoint remote || !IPAddress.IsLoopback(remote.Address))
                {
                    continue;
                }

                var parameters = await HandleClientAsync(client, cancellationToken).ConfigureAwait(false);
                if (parameters is not null)
                {
                    // Reparse is not allowed: TryAccept already consumed the attempt.
                    return parameters;
                }
            }
        }
    }

    private async Task<IReadOnlyDictionary<string, string>?> HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        try
        {
            using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            readTimeout.CancelAfter(TimeSpan.FromSeconds(10));

            await using var stream = client.GetStream();
            var rawHead = await ReadHttpHeadAsync(stream, readTimeout.Token).ConfigureAwait(false);
            IReadOnlyDictionary<string, string>? acceptedParameters = null;
            if (rawHead is not null && TryParseRequestUri(rawHead, out var requestUri))
            {
                if (Attempt.TryAccept(requestUri, out var parameters))
                {
                    acceptedParameters = parameters;
                }
            }

            var isAccepted = acceptedParameters is not null;
            try
            {
                await WriteHttpResponseAsync(stream, isAccepted, readTimeout.Token).ConfigureAwait(false);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Best-effort browser response; never discard an already-consumed OAuth callback if the socket closes.
                if (acceptedParameters is null)
                {
                    return null;
                }
            }

            return acceptedParameters;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string?> ReadHttpHeadAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        using var memory = new MemoryStream();

        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return null;
            }

            if (memory.Length + read > MaxTotalHeadBytes)
            {
                return null;
            }

            memory.Write(buffer, 0, read);
            var span = memory.GetBuffer().AsSpan(0, (int)memory.Length);
            var crlfEnd = span.IndexOf("\r\n\r\n"u8);
            if (crlfEnd >= 0)
            {
                return Encoding.ASCII.GetString(span[..crlfEnd]);
            }

            var lfEnd = span.IndexOf("\n\n"u8);
            if (lfEnd >= 0)
            {
                return Encoding.ASCII.GetString(span[..lfEnd]);
            }
        }
    }

    private bool TryParseRequestUri(string rawHead, [NotNullWhen(true)] out Uri? requestUri)
    {
        requestUri = null;
        var firstBreak = rawHead.IndexOf('\n');
        var requestLine = (firstBreak >= 0 ? rawHead[..firstBreak] : rawHead).TrimEnd('\r');
        var headerBlock = firstBreak >= 0 ? rawHead[(firstBreak + 1)..] : string.Empty;

        if (requestLine.Length == 0 || requestLine.Length > MaxRequestLineChars || headerBlock.Length > MaxHeaderBytes)
        {
            return false;
        }

        var parts = requestLine.Split(' ');
        if (parts.Length != 3 || parts[0] != "GET" || !parts[2].StartsWith("HTTP/", StringComparison.Ordinal))
        {
            return false;
        }

        // Enforce HasEntityBody == false semantics.
        foreach (var rawLine in headerBlock.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0) continue;

            var colon = line.IndexOf(':');
            if (colon <= 0) return false;

            var name = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) &&
                (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var contentLength) || contentLength != 0))
            {
                return false;
            }
        }

        var target = parts[1];
        if (!target.StartsWith('/'))
        {
            return false;
        }

        return Uri.TryCreate($"http://127.0.0.1:{_port}{target}", UriKind.Absolute, out requestUri);
    }

    private async Task WriteHttpResponseAsync(NetworkStream stream, bool isAccepted, CancellationToken cancellationToken)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(isAccepted ? _successBody : _errorBody);
        var statusLine = isAccepted ? "HTTP/1.1 200 OK\r\n" : "HTTP/1.1 400 Bad Request\r\n";
        var headers =
            statusLine +
            $"Content-Type: {_contentType}\r\n" +
            $"Content-Length: {bodyBytes.Length.ToString(CultureInfo.InvariantCulture)}\r\n" +
            "Cache-Control: no-store\r\n" +
            "Content-Security-Policy: default-src 'none'; frame-ancestors 'none'\r\n" +
            "Referrer-Policy: no-referrer\r\n" +
            "Connection: close\r\n" +
            "\r\n";
        var headerBytes = Encoding.ASCII.GetBytes(headers);

        await stream.WriteAsync(headerBytes, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(bodyBytes, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private void StopListener()
    {
        try
        {
            _listener.Stop();
        }
        catch (SocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            StopListener();
        }
    }
}
