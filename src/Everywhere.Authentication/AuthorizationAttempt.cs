using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace Everywhere.Authentication;

/// <summary>
/// Owns the state, nonce, and PKCE material for an authorization attempt.
/// </summary>
/// <param name="redirectUri">The absolute callback URI whose scheme, host, port, and path must match.</param>
public sealed class AuthorizationAttempt(Uri redirectUri)
{
    /// <summary>
    /// Gets the callback destination bound to this attempt.
    /// </summary>
    public Uri RedirectUri { get; } = redirectUri;

    /// <summary>
    /// Gets the random callback correlation value.
    /// </summary>
    public string State { get; } = RandomValue();

    /// <summary>
    /// Gets the nonce used to bind a returned identity token to this authorization.
    /// </summary>
    public string Nonce { get; } = RandomValue();

    /// <summary>
    /// Gets the secret PKCE verifier sent only during code exchange.
    /// </summary>
    public string Verifier { get; } = RandomValue();

    /// <summary>
    /// Gets the base64url-encoded SHA-256 challenge for the authorization request.
    /// </summary>
    public string Challenge => Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(Verifier)));

    private int _consumed;

    /// <summary>
    /// Validates and atomically consumes a matching callback, rejecting duplicate decoded query keys.
    /// Invalid callbacks leave the attempt available; concurrent valid callbacks have one winner.
    /// </summary>
    /// <param name="uri">The absolute callback URI received from the browser.</param>
    /// <param name="parameters">Decoded callback values on success; an empty dictionary on rejection.</param>
    /// <returns>Whether this caller consumed the attempt. The caller must still validate code or error fields.</returns>
    public bool TryAccept(Uri uri, out IReadOnlyDictionary<string, string> parameters)
    {
        parameters = new Dictionary<string, string>();
        if (Volatile.Read(ref _consumed) != 0 ||
            uri.Scheme != RedirectUri.Scheme ||
            uri.Host != RedirectUri.Host ||
            uri.Port != RedirectUri.Port ||
            uri.AbsolutePath != RedirectUri.AbsolutePath ||
            uri.UserInfo.Length != 0 ||
            uri.Fragment.Length != 0 ||
            uri.Query.Length > 16_384)
        {
            return false;
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = pair.Split('=', 2);
                var name = Uri.UnescapeDataString(parts[0].Replace('+', ' '));
                var value = parts.Length == 2 ? Uri.UnescapeDataString(parts[1].Replace('+', ' ')) : string.Empty;
                if (!values.TryAdd(name, value)) return false;
            }
        }
        catch (UriFormatException)
        {
            return false;
        }

        if (!values.TryGetValue("state", out var state) || !FixedEquals(State, state)) return false;
        if (Interlocked.CompareExchange(ref _consumed, 1, 0) != 0) return false;

        parameters = values;
        return true;
    }

    /// <summary>
    /// Compares UTF-8 values using a fixed-time comparison for equal-length byte sequences.
    /// </summary>
    public static bool FixedEquals(string expected, string actual) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(actual));

    private static string RandomValue() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
}
